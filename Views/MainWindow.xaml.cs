using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Shapes;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using System.Windows.Input;
using System.Windows.Media.Imaging;
using CurrentLyrics.Models;
using CurrentLyrics.Services;

namespace CurrentLyrics.Views;

public partial class MainWindow : Window
{
    private readonly PlayerController _player;
    private readonly AppSettings _settings;
    private readonly HotkeyManager _hotkeys = new();
    private DesktopLyricsWindow? _desktop;
    private SettingsWindow? _settingsWindow;
    private readonly System.Collections.ObjectModel.ObservableCollection<Song> _view = new();
    private bool _suppressPlaylistEvent;
    private bool _suppressToggle;
    private bool _libraryActive;
    private bool _wasOnlineView;
    private DispatcherTimer? _onlineSearchTimer;
    /// <summary>Last online keyword, kept while the box is cleared for local filtering.</summary>
    private string _savedOnlineKeyword = "";

    /// <summary>The five settings surfaces that live on the right in GlassUi mode.</summary>
    private enum ConfigPageKind { Appearance, Spectrum, DesktopLyrics, Download, Hotkeys }

    /// <summary>How a settings page should enter: immediately, from home, or from another settings page.</summary>
    private enum ConfigOpenEffect { None, FromHome, FromSettings }

    private UserControl? _configView;
    private ConfigPageKind? _configPage;
    private bool _configHotkeysOwned;
    /// <summary>设置页转场代号：打开/关闭/打断各加一，旧动画回调看到代号变了就作废。</summary>
    private int _configAnimGen;
    /// <summary>设置页已经逻辑关闭，但视觉上还留给「主页 → 播放页」那层一起淡出。</summary>
    private bool _configDeferredForPlayer;
    private TaskCompletionSource<bool>? _modalCompletion;
    private TaskCompletionSource<Playlist?>? _pickerCompletion;

    /// <summary>上次看到的「字幕透视翻转」，只在它变化时触发桌面歌词的翻转动画。</summary>
    private bool _lastLyricMirror;

    public MainWindow(PlayerController player)
    {
        InitializeComponent();
        _player = player;
        _settings = player.Settings;
        // 「字幕透视翻转」被改时，桌面歌词也要放同一个 3D 翻转动画；这个值记住上一次，
        // 用来把"用户真的拨了开关"和其他任何走 ApplySettings 的改动区分开。
        _lastLyricMirror = _settings.LyricMirror;

        // A throwaway/QA instance reads its data from a custom folder; say so in the title bar so it
        // is never mistaken for the real one (two identical windows side by side is how wrong
        // conclusions get made).
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DARIUS_DATA_DIR")))
            Title = "Darius Music · 测试环境";

        // 分层窗口（AllowsTransparency）是 WPF 的软件合成路径，只有桌面真的需要透出来时才用：
        // 透明背景模式，或「背景色不透明度 < 100% 且没有封面填满窗口」。有封面的配置继续走
        // 普通窗口（GPU 合成），否则 1.4.21 会让动画整体掉到软件帧率。
        _glassMode = Services.WindowChromePolicy.NeedsLayeredWindow(_settings);
        if (_glassMode) EnterGlassMode();
        else EnableFramelessWindow();

        _player.StateChanged += OnStateChanged;
        // 空格 = 播放/暂停。走窗口自己的 PreviewKeyDown，所以只有本程序在前台时才生效，
        // 也不占用全局热键（用户：当程序在前台时按空格暂停/播放，仅限最前台，不开放选项）。
        PreviewKeyDown += OnSpacePreviewKeyDown;
        // RegisterHotKey needs a real HWND, so the global chords are (re)applied as soon as the handle
        // exists — OnLoaded also calls ApplyHotkeys(), which is idempotent.
        SourceInitialized += (_, _) =>
        {
            _hotkeys.Attach(this);
            ApplyHotkeys();
        };
        // Slider 的类处理器先吃掉 PreviewMouseLeftButtonDown，用 += 挂的处理器收不到按下，
        // _seeking 永远是 false，松手时 EndSeek 就提前返回。统一用 handledEventsToo: true。
        sldProgress.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent,
            new System.Windows.Input.MouseButtonEventHandler((_, _) => _seeking = true), true);
        sldProgress.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent,
            new System.Windows.Input.MouseButtonEventHandler((_, _) => EndSeek()), true);
        sldProgress.AddHandler(UIElement.LostMouseCaptureEvent,
            new System.Windows.Input.MouseEventHandler((_, _) => EndSeek()), true);
        sldVolume.AddHandler(UIElement.PreviewMouseLeftButtonDownEvent,
            new System.Windows.Input.MouseButtonEventHandler((_, _) => _volumeDragging = true), true);
        sldVolume.AddHandler(UIElement.PreviewMouseLeftButtonUpEvent,
            new System.Windows.Input.MouseButtonEventHandler((_, _) => EndVolume()), true);
        sldVolume.AddHandler(UIElement.LostMouseCaptureEvent,
            new System.Windows.Input.MouseEventHandler((_, _) => EndVolume()), true);
        System.Windows.Media.CompositionTarget.Rendering += OnFrameTick;
        _player.TrackChanged += OnTrackChanged;
        _player.CoverChanged += OnCoverArrived;
        _player.ViewChanged += OnViewChanged;
        _player.Tick += OnTick;

        // The backdrop picture is sized from the window and the picture's own pixels, so a resize has to
        // redo that geometry — otherwise the framing drifts away from the no-blur case.
        SizeChanged += (_, _) =>
        {
            if (IsLoaded) ApplyThemeImageGeometry(EffectiveBackdropBlur());
            if (IsLoaded) ScheduleGhostBackdropPrewarm();
        };
        themeBackdrop.SizeChanged += (_, _) =>
        {
            if (IsLoaded) ApplyThemeImageGeometry(EffectiveBackdropBlur());
            if (IsLoaded) ScheduleGhostBackdropPrewarm();
        };
        dragLayer.SizeChanged += (_, _) =>
        {
            if (IsLoaded) ScheduleGhostBackdropPrewarm();
        };

        // Typing in the online view runs a server search; wait for the typing to stop so one keyword
        // does not become one request per keystroke.
        _onlineSearchTimer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(450) };
        _onlineSearchTimer.Tick += async (_, _) =>
        {
            _onlineSearchTimer.Stop();
            if (!_player.IsOnlineView) return;
            _savedOnlineKeyword = txtSearch.Text?.Trim() ?? "";
            await _player.ShowOnlineSearchAsync(txtSearch.Text);
        };

        // OnLoaded is wired from MainWindow.xaml; adding it again here ran it TWICE, which made every
        // hotkey fire twice (F8 flipped the switch on and straight back off, Ctrl+Q likewise, P played
        // and paused) — the user's "快捷键根本没生效".


        // Dragging or resizing the window runs a modal loop on this thread. Holding the page's lyric
        // painting for the duration is what makes the window follow the cursor instead of catching up
        // in steps (the page repaints eight lines plus their glow, several milliseconds each frame).
        SourceInitialized += (_, _) =>
        {
            if (PresentationSource.FromVisual(this) is System.Windows.Interop.HwndSource source)
                source.AddHook(WindowLoopHook);
        };

        Closed += (_, _) =>
        {
            // Always tear the overlay down first, and never let a cleanup exception keep the
            // process (and a frozen lyric frame) alive.
            try
            {
                // 记住「上次听到哪」，下次启动在后台恢复（只记本地文件）。
                _player.CaptureResume();
                // The settings save is debounced while a slider is dragged; flush it before exit.
                Services.SettingsStore.Save(_settings);
                _tray?.Dispose();
                _tray = null;
                _desktop?.Close();
                _settingsWindow?.Close();
                _downloadWindow?.Close();
                _player.Dispose();
            }
            catch { }
            finally
            {
                Application.Current.Shutdown();
            }
        };

        // Logging off / shutting Windows down must not be blocked by the minimize-on-close rule.
        Application.Current.SessionEnding += (_, _) => _forceExit = true;
    }

    /// <summary>True once something really wants the process gone (update restart, session end).</summary>
    private bool _forceExit;

    private TrayIcon? _tray;

    /// <summary>托盘图标：关窗口以后程序还在，得让用户看得见、也能从这里退出。</summary>
    private void EnsureTray()
    {
        if (_tray != null) return;
        try
        {
            _tray = new TrayIcon(ShowFromTray, ExitFromTray);
        }
        catch (Exception ex)
        {
            // 托盘建不起来也不能让「关窗口」变成崩溃：退回最小化，至少程序还在。
            _trayError = ex.GetType().Name + ": " + ex.Message;
        }
    }

    private string _trayError = "";

    private void ShowFromTray()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            Show();
            if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
            Activate();
            Topmost = Topmost;      // nudge it in front of the窗口 that was covering it
            UpdateOverlayForFocus();
        }));
    }

    private void ExitFromTray()
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _forceExit = true;
            Close();
        }));
    }

    /// <summary>真退出，绕过「关闭窗口最小化」（换权限重启、托盘「退出」都走这里）。</summary>
    public void ForceExit()
    {
        _forceExit = true;
        Application.Current.Shutdown();
    }

    /// <summary>关闭窗口在默认设置下只是缩到任务栏：歌继续放，桌面歌词也照旧。
    /// 界面外观 →「关闭窗口时最小化到任务栏」可以关掉，关掉就是真退出（老行为）。</summary>
    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (!_forceExit && _settings.MinimizeOnClose)
        {
            e.Cancel = true;
            EnsureTray();
            if (_tray != null) Hide();                 // 缩到托盘：任务栏按钮也收起来，只剩右下角图标
            else WindowState = WindowState.Minimized;  // 托盘没起来就退回最小化
            _tray?.ShowFirstHint();
            return;
        }
        base.OnClosing(e);
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        sldVolume.Value = _settings.Volume;
        // 音量条：点哪儿就跳到哪儿，按住还能继续拖（默认只按 LargeChange 跳一格）。
        sldVolume.IsMoveToPointEnabled = true;
        if (txtUpdateHint != null) txtUpdateHint.Text = "v" + Services.UpdateService.CurrentVersion;
        SetLyricsCheckbox(_settings.Enabled);
        btnPlayAll.IsEnabled = false;
        ApplySpectrumLayer();
        ApplyAppearance();
        AttachGlassMenus();

        if (_settings.Enabled)
        {
            // Prepare the overlay, but keep it off the app's own window: it becomes visible as
            // soon as this window loses focus (i.e. when the user goes back to the desktop).
            EnsureDesktopLyrics();
            UpdateOverlayForFocus();
        }

        lstSongs.ItemsSource = _view;
        _player.PlaylistsChanged += RefreshPlaylists;
        _player.ModeChanged += UpdatePlayModeUi;
        UpdatePlayModeUi();
        lstPlaylists.ItemsSource = _player.Playlists;

        // 快捷键：修饰键组合和 F1~F24 走系统级注册；只按字母/数字的那些留给窗口自己处理。
        _hotkeys.Attach(this);
        _hotkeys.Pressed -= OnHotkey;   // never stack two handlers on one chord
        _hotkeys.Pressed += OnHotkey;
        ApplyHotkeys();
        PreviewKeyDown += OnWindowPreviewKeyDown;

        // Local library only: no account, no WSA.
        try { await _player.ShowLibraryAsync(); }
        catch { }
        // 上次听着的那首歌：同一套界面里把歌、歌单、进度条放回原位，不弹任何窗口。
        TryRestoreLastSession();
        ScheduleGhostBackdropPrewarm();

        // Preview/QA hook: DARIUS_DEBUG_CONFIG_PAGE=download|appearance|spectrum|lyrics|hotkeys
        // opens a right-side config page right after startup so it can be screenshotted.
        var debugPage = Environment.GetEnvironmentVariable("DARIUS_DEBUG_CONFIG_PAGE");
        if (!string.IsNullOrWhiteSpace(debugPage))
        {
            switch (debugPage.Trim().ToLowerInvariant())
            {
                case "appearance": OpenConfigPage(ConfigPageKind.Appearance); break;
                case "spectrum": OpenConfigPage(ConfigPageKind.Spectrum); break;
                case "lyrics": OpenConfigPage(ConfigPageKind.DesktopLyrics); break;
                case "download": OpenConfigPage(ConfigPageKind.Download); break;
                case "hotkeys": OpenConfigPage(ConfigPageKind.Hotkeys); break;
            }
        }
    }

    /// <summary>
    /// 恢复上次的会话：先切回当时那个歌单，再把歌放进播放条、把进度条推上次的位置（暂停状态，
    /// 不自动播放）。整段在后台完成；文件不在了就静默跳过。
    /// </summary>
    private async void TryRestoreLastSession()
    {
        try
        {
            var path = (_settings.ResumeSongPath ?? "").Trim();
            if (path.Length == 0 || !System.IO.File.Exists(path)) return;
            var playlistName = (_settings.ResumePlaylist ?? "").Trim();
            if (playlistName.Length > 0)
            {
                var playlist = _player.Playlists.FirstOrDefault(p =>
                    string.Equals(p.Name, playlistName, StringComparison.OrdinalIgnoreCase));
                if (playlist != null && !ReferenceEquals(_player.Playlists, null))
                    await _player.ShowPlaylistAsync(playlist);
            }
            if (_player.Songs.Count == 0) await _player.ShowLibraryAsync();
            var song = _player.Songs.FirstOrDefault(s => string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase));
            if (song == null)
            {
                var name = System.IO.Path.GetFileName(path);
                song = _player.Songs.FirstOrDefault(s =>
                    string.Equals(System.IO.Path.GetFileName(s.Path), name, StringComparison.OrdinalIgnoreCase));
            }
            if (song == null) return;
            _player.PrepareResume(song, _settings.ResumePositionMs);
            var seconds = Math.Clamp(_settings.ResumePositionMs / 1000.0, 0, Math.Max(0, sldProgress.Maximum));
            // 这一步只是把进度条摆到上次的位置，不能当成用户拖动：以前它触发 OnProgressChanged →
            // Seek()，而此时媒体还是「打开但没播过」的暂停态，Position 会被静默忽略（seek.log 里
            // took=False），锚点又被改回 0 —— 用户看到的就是「恢复后进度条是 0:00、按播放没反应」。
            _restoringResume = true;
            try { sldProgress.Value = seconds; }
            finally { _restoringResume = false; }
            txtPos.Text = TimeSpan.FromSeconds(seconds).ToString(seconds >= 3600 ? @"h\:mm\:ss" : @"m\:ss");
        }
        catch { }
    }

    private void OnWindowPreviewKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        var key = HotkeyText.NormalizeKey(e);
        // The in-app prompt owns Enter/Escape while it is up; all other keys go to its text box.
        if (modalLayer.Visibility == Visibility.Visible)
        {
            if (key == Key.Enter)
            {
                OnModalOk(this, new RoutedEventArgs());
                e.Handled = true;
            }
            else if (key == Key.Escape)
            {
                OnModalCancel(this, new RoutedEventArgs());
                e.Handled = true;
            }
            return;
        }
        if (pickerLayer.Visibility == Visibility.Visible)
        {
            if (key == Key.Escape)
            {
                OnPickerCancel(this, new RoutedEventArgs());
                e.Handled = true;
            }
            return;
        }
        // Diagnostics only: every legal chord is global now, so nothing here can consume a key.
        _hotkeys.NoteLocalKey(key, System.Windows.Input.Keyboard.Modifiers);
        // On a config page F11 must reach the Hotkey page's recorder instead of maximizing the window.
        if (configHost.Visibility == Visibility.Visible) return;
        // F11：最大化 / 还原。透明背景的玻璃窗口没有系统标题栏（也就没有还原按钮），拖最大化窗口
        // 也不起作用，所以给一个键盘出口。只在窗口自己在前台时管，不抢别的程序的 F11。
        if (key == System.Windows.Input.Key.F11 &&
            System.Windows.Input.Keyboard.Modifiers == System.Windows.Input.ModifierKeys.None)
        {
            WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
            e.Handled = true;
        }
    }

    /// <summary>
    /// Gives the main-window context menus a live, blurred copy of the content actually behind them.
    /// The menu itself is a WPF Popup (a separate HWND), so a semi-transparent fill would show the
    /// desktop instead of the app; a VisualBrush crop of the main visual is the reliable live source.
    /// </summary>
    private void AttachGlassMenus()
    {
        if (!_settings.GlassUi) return;
        var menus = new[]
        {
            btnLocal.ContextMenu, btnOnline.ContextMenu, lstPlaylists.ContextMenu, lstSongs.ContextMenu,
        };
        foreach (var menu in menus)
        {
            if (menu == null) continue;
            menu.Opened += OnGlassContextMenuOpened;
        }
    }

    private void OnGlassContextMenuOpened(object sender, RoutedEventArgs e)
    {
        if (!_settings.GlassUi || sender is not ContextMenu menu) return;
        // Waits for the menu to be measured; then the crop matches the menu's real size.
        menu.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Render, new Action(() =>
        {
            if (!menu.IsOpen || menu.ActualWidth < 8 || menu.ActualHeight < 8) return;
            try
            {
                var screen = menu.PointToScreen(new Point(0, 0));
                var origin = rootGrid.PointFromScreen(screen);
                double w = menu.ActualWidth, h = menu.ActualHeight;
                var brush = new VisualBrush(rootGrid)
                {
                    Stretch = Stretch.Fill,
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect(origin.X, origin.Y, w, h),
                    ViewportUnits = BrushMappingMode.Absolute,
                    Viewport = new Rect(0, 0, w, h),
                };
                var tint = new SolidColorBrush(Color.FromArgb(0x99, 0x0B, 0x12, 0x1E));
                var blur = new System.Windows.Media.Effects.BlurEffect
                {
                    Radius = 18,
                    RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance,
                };
                // The Popup's template lives in a namescope where DynamicResource lookup does not
                // reliably reach the ContextMenu, so hand the brushes over through attached
                // properties bound by the template.
                GlassMenuProps.SetBackdrop(menu, brush);
                GlassMenuProps.SetTint(menu, tint);
                GlassMenuProps.SetBackdropEffect(menu, blur);
            }
            catch { }
        }));
    }

    /// <summary>Pushes the five bindings from settings into the registrar. Returns the actions whose
    /// chord could not be taken (another application already owns it).</summary>
    private IReadOnlyList<HotkeyAction> ApplyHotkeys()
    {
        // OnLoaded already attached, but a retry here keeps the window's message hook alive if the
        // handle was not ready yet (Attach is a no-op once it is).
        _hotkeys.Attach(this);
        var map = new Dictionary<HotkeyAction, string>
        {
            [HotkeyAction.AboveApps] = _settings.KeyAboveApps,
            [HotkeyAction.ToggleLyrics] = _settings.KeyLyrics,
            [HotkeyAction.PlayPause] = _settings.KeyPlayPause,
            [HotkeyAction.Next] = _settings.KeyNext,
            [HotkeyAction.Previous] = _settings.KeyPrevious,
            [HotkeyAction.TransparentBg] = _settings.KeyTransparentBg,
            [HotkeyAction.CleanUi] = _settings.KeyCleanUi,
        };
        _hotkeys.Apply(map);
        return _hotkeys.Failed.ToList();
    }

    /// <summary>
    /// 空格键：暂停 / 继续。只在窗口级生效（程序不在前台时收不到，所以不会像全局热键那样抢别的程序），
    /// 搜索框和下拉框有焦点时不拦——那里空格得能正常输入；按住不重复切换。
    /// </summary>
    private void OnSpacePreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Space || e.IsRepeat) return;
        if (Keyboard.FocusedElement is System.Windows.Controls.Primitives.TextBoxBase) return;
        if (Keyboard.FocusedElement is System.Windows.Controls.PasswordBox) return;
        if (Keyboard.FocusedElement is System.Windows.Controls.ComboBox) return;
        // Do not play/pause while a settings page or modal is open: in the Hotkey page Space can
        // be the next chord the user is recording, and elsewhere Space should activate the control.
        if (configHost.Visibility == Visibility.Visible) return;
        if (modalLayer.Visibility == Visibility.Visible) return;
        if (pickerLayer.Visibility == Visibility.Visible) return;
        e.Handled = true;
        _player.Toggle();
    }

    /// <summary>One place where a hotkey turns into the same call a button would make.</summary>
    private void OnHotkey(HotkeyAction action)
    {
        Services.HotkeyManager.Log($"ACTION {action} active={IsActive}");
        try
        {
            switch (action)
            {
                case HotkeyAction.AboveApps:
                    _settings.OverlayAboveApps = !_settings.OverlayAboveApps;
                    SettingsStore.Save(_settings);
                    _desktop?.ApplySettings(_settings);
                    // 「置顶」在普通窗口下看不出任何变化（歌词本来就是 topmost 的，这一项只对全屏/其他
                    // 置顶窗口起作用），所以必须给一句确认，否则用户只能认为键没反应。
                    ShowHotkeyToast(_settings.OverlayAboveApps
                        ? "已置顶：歌词显示在其他应用上方"
                        : "已取消置顶：歌词回到普通窗口层级");
                    break;
                case HotkeyAction.ToggleLyrics:
                    SetLyricsEnabled(!_settings.Enabled, save: true);
                    break;
                case HotkeyAction.PlayPause:
                    if (_player.Current == null) ShowHotkeyToast("还没有正在播放的歌");
                    else _player.Toggle();
                    break;
                case HotkeyAction.Next:
                    _player.Next();
                    break;
                case HotkeyAction.Previous:
                    _player.Previous();
                    break;
                case HotkeyAction.TransparentBg:
                {
                    // 00RRGGBB ↔ RRGGBB：颜色本身留着，只切 alpha。
                    var surface = Services.Palette.Normalize(_settings.ThemeSurface, Services.Palette.DefaultSurface);
                    string rgb = surface.Length == 8 ? surface.Substring(2) : surface;
                    bool wasClear = !Services.Palette.SurfaceEnabled(surface);
                    _settings.ThemeSurface = wasClear ? rgb : "00" + rgb;
                    SettingsStore.Save(_settings);
                    ApplyAppearance();
                    if (!_glassMode) ShowHotkeyToast("透明背景需要重启后生效");
                    else ShowHotkeyToast(wasClear ? "背景：实色" : "背景：全透明");
                    break;
                }
                case HotkeyAction.CleanUi:
                    ToggleCleanUi();
                    break;
            }
        }
        catch (Exception ex)
        {
            _hotkeyLog.Add($"{DateTime.Now:HH:mm:ss.fff} {action} THREW {ex.GetType().Name}: {ex.Message}");
            return;
        }
        _hotkeyLog.Add($"{DateTime.Now:HH:mm:ss.fff} {action} enabled={_settings.Enabled} " +
                       $"above={_settings.OverlayAboveApps} playing={_player.PlaybackState} cur={_player.Current?.Title}");
    }

    private readonly List<string> _hotkeyLog = new();

    private Border? _toast;
    private DispatcherTimer? _toastTimer;

    /// <summary>Confirmation for a hotkey whose effect is not visible on screen (置顶 / 没有歌可放).
    /// Prefers the desktop overlay when it is on screen — that is what the user is looking at while
    /// pressing global keys — and falls back to this window.</summary>
    internal void ShowHotkeyToast(string text)
    {
        if (_desktop is { IsVisible: true })
        {
            _desktop.ShowToast(text);
            return;
        }
        ShowToast(text);
    }

    private void ShowToast(string text)
    {
        if (Content is not Grid root) return;
        if (_toast == null)
        {
            var label = new TextBlock
            {
                FontSize = 12.5,
                Foreground = Brushes.White,
                TextAlignment = TextAlignment.Center,
            };
            _toast = new Border
            {
                Child = label,
                Background = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(0xE0, 0x16, 0x14, 0x1E)),
                BorderBrush = new System.Windows.Media.SolidColorBrush(
                    System.Windows.Media.Color.FromArgb(0x40, 0xFF, 0xFF, 0xFF)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(10),
                Padding = new Thickness(14, 7, 14, 7),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Bottom,
                Margin = new Thickness(0, 0, 0, 92),
                IsHitTestVisible = false,
                Opacity = 0,
            };
            Grid.SetColumnSpan(_toast, 2);
            Panel.SetZIndex(_toast, 60);
            root.Children.Add(_toast);
            _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
            _toastTimer.Tick += (_, _) =>
            {
                _toastTimer!.Stop();
                if (_toast != null) _toast.Opacity = 0;
            };
        }
        ((TextBlock)_toast.Child).Text = text;
        _toast.Opacity = 1;
        _toastTimer!.Stop();
        _toastTimer.Start();
    }

    /// <summary>The HWND the global chords were registered on (QA posts WM_HOTKEY straight to it).</summary>
    public IntPtr DebugHotkeyHandle => _hotkeys.Handle;

    /// <summary>QA (--key-qa): registration state plus every action that actually fired, so a hotkey
    /// that is bound but silent can be told apart from one that never reaches the app.</summary>
    /// <summary>QA: 进度条与播放器对不上时用这个看（恢复进度那个 bug）。</summary>
    public string DebugProgress =>
        $"slider={sldProgress.Value:0.0}s max={sldProgress.Maximum:0.0}s raw={_player.RawPositionMs:0}ms " +
        $"playing={_player.PlaybackState} seeking={_seeking}";

    public string DebugHotkeys =>
        $"registered={_hotkeys.RegisteredCount} failed={_hotkeys.Failed.Count} {_hotkeys.HookState} " +
        $"hwnd={_hotkeys.Handle} hookCalls={_hotkeys.HookCalls} msgs=[{string.Join(";", _hotkeys.MessageLog.TakeLast(4))}] " +
        $"codes=[{string.Join(",", _hotkeys.FailCodes.Select(kv => $"{kv.Key}={kv.Value}"))}] " +
        $"keys=[{_hotkeys.LastLocalKey}] log=[{string.Join(" | ", _hotkeyLog)}]";

    /// <summary>Programmatic equivalent of the 桌面歌词 switch, for the hotkey path.</summary>
    private void SetLyricsEnabled(bool enabled, bool save)
    {
        _settings.Enabled = enabled;
        SetLyricsCheckbox(enabled);
        if (save) SettingsStore.Save(_settings);
        if (enabled) ShowDesktopLyrics();
        else _desktop?.Hide();
        UpdateOverlayForFocus();
    }

    private bool _glassMode;

    /// <summary>Layered-window mode, used when 背景色=透明. Borderless (WPF requires it), resizable
    /// through WindowChrome, with a hand-rolled drag strip and window buttons.</summary>
    /// <summary>
    /// Normal (non-transparent) window without the native Windows title bar. WindowChrome keeps
    /// edge resizing; the top 46px still drags unless it lands on a clickable control.
    /// </summary>
    private void EnableFramelessWindow()
    {
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.CanResize;
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(7),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });

        PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            if (e.GetPosition(this).Y > 46) return;
            if (e.OriginalSource is DependencyObject source && HasClickableAncestor(source)) return;
            if (e.ClickCount == 2)
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                return;
            }
            try { DragMove(); } catch { }
        };

        if (Content is Grid root)
        {
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 6, 10, 0),
            };
            buttons.Children.Add(WindowButton("—", () => WindowState = WindowState.Minimized));
            buttons.Children.Add(WindowButton("✕", Close));
            Grid.SetColumnSpan(buttons, 2);
            Panel.SetZIndex(buttons, 200);
            root.Children.Add(buttons);
            _glassButtons = buttons;
            ApplyCleanUiVisibility();
        }
    }

    private void EnterGlassMode()
    {
        WindowStyle = WindowStyle.None;
        AllowsTransparency = true;
        // 1/255 alpha, not 0: a layered window hit-tests per pixel, so a fully transparent client lets
        // every click fall through to the app below (the window could not even be dragged).
        Background = new SolidColorBrush(Color.FromArgb(1, 0, 0, 0));
        ResizeMode = ResizeMode.CanResize;
        System.Windows.Shell.WindowChrome.SetWindowChrome(this, new System.Windows.Shell.WindowChrome
        {
            CaptionHeight = 0,
            ResizeBorderThickness = new Thickness(7),
            GlassFrameThickness = new Thickness(0),
            CornerRadius = new CornerRadius(0),
            UseAeroCaptionButtons = false,
        });

        PreviewMouseLeftButtonDown += (_, e) =>
        {
            if (e.ButtonState != MouseButtonState.Pressed) return;
            if (e.GetPosition(this).Y > 46) return;
            // Buttons / search box / sliders keep their own clicks.
            if (e.OriginalSource is DependencyObject source && HasClickableAncestor(source)) return;
            if (e.ClickCount == 2)
            {
                WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
                return;
            }
            try { DragMove(); } catch { }
        };

        if (Content is Grid root)
        {
            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Top,
                Margin = new Thickness(0, 6, 10, 0),
            };
            buttons.Children.Add(WindowButton("—", () =>
            {
                WindowState = WindowState.Minimized;
            }));
            buttons.Children.Add(WindowButton("✕", Close));
            Grid.SetColumnSpan(buttons, 2);
            Panel.SetZIndex(buttons, 200);
            root.Children.Add(buttons);
            _glassButtons = buttons;
            // 已经处于「清除界面」时，新加进来的窗口按钮也要跟着藏起来。
            ApplyCleanUiVisibility();
        }
    }

    private Button WindowButton(string glyph, Action action)
    {
        var button = new Button
        {
            Content = new TextBlock { Text = glyph, FontSize = 13 },
            Width = 30,
            Height = 24,
            Margin = new Thickness(4, 0, 0, 0),
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Foreground = (Brush)FindResource("TextDimBrush"),
            Cursor = System.Windows.Input.Cursors.Hand,
            Focusable = false,
        };
        button.Click += (_, _) => action();
        return button;
    }

    private static bool HasClickableAncestor(DependencyObject source)
    {
        for (DependencyObject? node = source; node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is Button or TextBox or Slider or ComboBox or CheckBox or ScrollBar or Thumb
                or ListBoxItem or MenuItem or ToggleButton) return true;
            if (node is Window) break;
        }
        return false;
    }

    public bool DebugGlassMode => _glassMode;

    /// <summary>Used by control-level hover glass to find the live window backdrop.</summary>
    internal bool IsInAppGlassMode => _settings.GlassUi;
    internal FrameworkElement GlassRootVisual => rootGrid;

    /// <summary>QA: opens the song context menu at a fixed spot so its glass backdrop can be rendered.</summary>
    internal ContextMenu? DebugSongMenu => lstSongs.ContextMenu;

    internal void DebugOpenSongMenu(double x = 520, double y = 140)
    {
        if (lstSongs.ContextMenu is not { } menu) return;
        if (lstSongs.SelectedItem == null && lstSongs.Items.Count > 0) lstSongs.SelectedItem = lstSongs.Items[0];
        if (lstSongs.SelectedItem is Song song)
        {
            miDownload.Visibility = song.Source == SongSource.Netease ? Visibility.Visible : Visibility.Collapsed;
            miSaveAs.Visibility = Visibility.Visible;
            miAddPlaylist.Visibility = Visibility.Visible;
        }
        menu.PlacementTarget = lstSongs;
        menu.Placement = PlacementMode.Relative;
        menu.HorizontalOffset = x;
        menu.VerticalOffset = y;
        menu.IsOpen = true;
    }

    private HotkeyWindow? _hotkeyWindow;

    private void OnOpenHotkeysClick(object sender, RoutedEventArgs e)
    {
        if (TryOpenConfigPage(ConfigPageKind.Hotkeys)) return;
        if (_hotkeyWindow is { IsVisible: true })
        {
            _hotkeyWindow.Activate();
            return;
        }
        _hotkeyWindow = new HotkeyWindow(_settings, () =>
        {
            SettingsStore.Save(_settings);
            return ApplyHotkeys();
        }) { Owner = this };
        // While the page is recording, the keyboard hook must not eat the keys being captured.
        _hotkeys.HookEnabled = false;
        _hotkeyWindow.Closed += (_, _) =>
        {
            _hotkeys.HookEnabled = true;
            _hotkeyWindow = null;
        };
        _hotkeyWindow.Show();
    }

    /// <summary>Switch state is the only thing that decides whether the overlay is on screen.</summary>
    private void UpdateOverlayForFocus()
    {
        if (_desktop == null) return;
        if (_settings.Enabled)
        {
            if (!_desktop.IsVisible) _desktop.Show();
        }
        else
        {
            _desktop.Hide();
        }
    }

    /// <summary>Programmatic switch update must not be mistaken for a user click.</summary>
    private void SetLyricsCheckbox(bool enabled)
    {
        _suppressToggle = true;
        chkLyrics.IsChecked = enabled;
        _suppressToggle = false;
    }


    // ---------- playlists ----------
    private const string AudioFilter =
        "音频文件|*.mp3;*.flac;*.m4a;*.aac;*.wav;*.ogg;*.opus;*.wma;*.aiff;*.aif;*.ape|所有文件|*.*";

    private void RefreshPlaylists()
    {
        Dispatcher.Invoke(() =>
        {
            // Counts follow the files on disk, so the sidebar never claims songs the view cannot show.
            _player.RefreshPlaylistCounts();
            foreach (var playlist in _player.Playlists)
                playlist.CoverImage ??= _player.ResolvePlaylistCover(playlist);
            lstPlaylists.Items.Refresh();
        });
    }

    private async void OnNewPlaylistClick(object sender, RoutedEventArgs e)
    {
        CloseConfigPage();
        string? name;
        if (_settings.GlassUi)
        {
            name = await ShowPromptAsync("新建歌单", "新建歌单", "之后可以右键歌单重命名、换封面");
        }
        else
        {
            var prompt = new PromptWindow("新建歌单", "新建歌单", "之后可以右键歌单重命名、换封面") { Owner = this };
            if (prompt.ShowDialog() != true) return;
            name = prompt.Value;
        }
        if (name == null) return;
        var playlist = _player.CreatePlaylist(name);
        RefreshPlaylists();
        lstPlaylists.SelectedItem = playlist;
    }

    private async void OnPlaylistSelected(object sender, SelectionChangedEventArgs e)
    {
        if (_refreshingSidebar) return;
        if (lstPlaylists.SelectedItem is not Playlist playlist) return;
        await OpenPlaylistAsync(playlist);
    }

    /// <summary>Clicking the row that is already open re-reads it: files may have been added, moved
    /// or renamed since it was opened. SelectionChanged never fires for the already-selected row, so
    /// the second click used to do nothing at all (user report, 2026-11-26).</summary>
    private async void OnPlaylistItemClick(object sender, MouseButtonEventArgs e)
    {
        _playlistClickLog = $"entered button={e.ChangedButton} src={e.OriginalSource?.GetType().Name}";
        if (e.ChangedButton != System.Windows.Input.MouseButton.Left) return;
        if (e.OriginalSource is not DependencyObject source) { _playlistClickLog += " bail=no-source"; return; }
        if (ItemsControl.ContainerFromElement(lstPlaylists, source) is not ListBoxItem row)
        {
            _playlistClickLog += " bail=no-container";
            return;
        }
        if (row.DataContext is not Playlist clicked) { _playlistClickLog += " bail=not-playlist"; return; }
        // A different row is left to SelectionChanged; this branch is the "same row again" case.
        if (!ReferenceEquals(clicked, lstPlaylists.SelectedItem))
        {
            _playlistClickLog += " bail=other-row";
            return;
        }
        _playlistClickLog += " -> reopen";
        e.Handled = true;
        await OpenPlaylistAsync(clicked);
    }

    private string _playlistClickLog = "";

    /// <summary>QA: what the re-click handler saw and decided.</summary>
    internal string DebugPlaylistClickLog => _playlistClickLog;

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    /// <summary>QA: open the row menu through the real window message path (WM_RBUTTONDOWN/UP), which
    /// is what a right-click delivers — the only way the submenu behaves as it does for the user.</summary>
    internal void DebugPostRightClick(double x, double y)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        int px = (int)Math.Round(x * dpi.DpiScaleX);
        int py = (int)Math.Round(y * dpi.DpiScaleY);
        int packed = (py << 16) | (px & 0xFFFF);
        PostMessage(hwnd, 0x0204, (IntPtr)2, (IntPtr)packed);   // WM_RBUTTONDOWN
        PostMessage(hwnd, 0x0205, IntPtr.Zero, (IntPtr)packed); // WM_RBUTTONUP
    }

    /// <summary>QA: is the row menu open, and what does the picker entry look like.</summary>
    internal string DebugSongMenuState()
    {
        var items = lstSongs.ContextMenu?.Items.OfType<MenuItem>().Select(i => i.Header as string ?? "?") ?? Enumerable.Empty<string>();
        return $"menuOpen={lstSongs.ContextMenu?.IsOpen == true} " +
               $"addHeader='{miAddPlaylist.Header}' addVisible={miAddPlaylist.Visibility} " +
               $"items=[{string.Join(" | ", items)}]";
    }

    /// <summary>QA: open the playlist picker for the first row and report its rows.</summary>
    internal string DebugOpenPlaylistPicker()
    {
        var song = _view.FirstOrDefault();
        if (song == null) return "no rows";
        var picker = new PlaylistPickerWindow(song.DisplayTitle, _player.Playlists) { Owner = this };
        picker.Show();
        _debugPicker = picker;
        return $"song='{song.DisplayTitle}' rows=[{string.Join(" | ", picker.DebugRows())}]";
    }

    private PlaylistPickerWindow? _debugPicker;

    /// <summary>QA: the picker window currently on screen.</summary>
    internal PlaylistPickerWindow? DebugPickerWindow => _debugPicker;

    /// <summary>QA: click the nth row of the open picker.</summary>
    internal string DebugPickRow(int index)
    {
        if (_debugPicker == null) return "picker not open";
        _debugPicker.DebugPick(index);
        var picked = _debugPicker.Selected;
        var created = _debugPicker.CreateDefault;
        var titles = string.Join(" | ", _debugPicker.DebugRows());
        _debugPicker.Close();
        _debugPicker = null;
        return $"picked='{picked?.Name ?? "(default)"}' createDefault={created} had=[{titles}]";
    }

    /// <summary>QA: close any open menus.</summary>
    internal void DebugCloseMenus()
    {
        if (lstSongs.ContextMenu is { } menu) menu.IsOpen = false;
    }

    /// <summary>QA: 另存到 a local row without the folder dialog.</summary>
    internal string DebugSaveLocalTo(int rowIndex, string folder)
    {
        if (rowIndex < 0 || rowIndex >= _view.Count) return $"index {rowIndex} out of range";
        var song = _view[rowIndex];
        if (song.Source != SongSource.Local) return "not a local row";
        var (ok, message) = CopySongWithSidecars(song.Path, folder);
        return ok ? $"ok file='{message}'" : "failed: " + message;
    }

    /// <summary>QA: deliver a real left button click through the window message path (what a mouse
    /// actually produces) at a point in this window's DIP coordinates.</summary>
    internal void DebugPostLeftClick(double x, double y)
    {
        var hwnd = new System.Windows.Interop.WindowInteropHelper(this).Handle;
        if (hwnd == IntPtr.Zero) return;
        var dpi = System.Windows.Media.VisualTreeHelper.GetDpi(this);
        int px = (int)Math.Round(x * dpi.DpiScaleX);
        int py = (int)Math.Round(y * dpi.DpiScaleY);
        int packed = (py << 16) | (px & 0xFFFF);
        PostMessage(hwnd, 0x0201, (IntPtr)1, (IntPtr)packed);   // WM_LBUTTONDOWN
        PostMessage(hwnd, 0x0202, IntPtr.Zero, (IntPtr)packed); // WM_LBUTTONUP
    }

    /// <summary>Every path that opens a playlist goes through here, so the QA counter sees them all.</summary>
    private async Task OpenPlaylistAsync(Playlist playlist)
    {
        CloseConfigPage();
        _playlistOpens++;
        await _player.ShowPlaylistAsync(playlist);
        // The row's "N 首" comes from a computed property; rebinding the row here keeps the sidebar
        // in step with the rows that were just re-read from disk.
        if (_refreshingSidebar) return;
        _refreshingSidebar = true;
        try
        {
            var keep = lstPlaylists.SelectedItem;
            lstPlaylists.Items.Refresh();
            if (!ReferenceEquals(lstPlaylists.SelectedItem, keep)) lstPlaylists.SelectedItem = keep;
        }
        catch (Exception ex) { _playlistClickLog += " refresh-failed:" + ex.GetType().Name + ":" + ex.Message; }
        finally { _refreshingSidebar = false; }
    }

    private bool _refreshingSidebar;

    private int _playlistOpens;

    /// <summary>QA: how many times a playlist was opened/refreshed.</summary>
    internal int DebugPlaylistOpens => _playlistOpens;

    private void OnPlaylistAddSongs(object sender, RoutedEventArgs e)
    {
        var playlist = lstPlaylists.SelectedItem as Playlist ?? _player.Playlists.LastOrDefault();
        bool created = false;
        if (playlist == null)
        {
            // With no playlists this used to be a dead end ("请先新建一个歌单。"): create 默认歌单 and
            // let the picker continue, the same way「添加到歌单…」does.
            playlist = _player.CreatePlaylist("默认歌单");
            created = true;
            RefreshPlaylists();
            lstPlaylists.SelectedItem = playlist;
        }
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = $"添加到「{playlist.Name}」",
            Multiselect = true,
            Filter = AudioFilter,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        var added = _player.AddToPlaylist(playlist, dialog.FileNames);
        RefreshPlaylists();
        txtViewSub.Text = $"已添加 {added} 首到「{playlist.Name}」" + (created ? "（新建）" : "");
    }

    private async void OnPlaylistRename(object sender, RoutedEventArgs e)
    {
        if (lstPlaylists.SelectedItem is not Playlist playlist) return;
        string? name;
        if (_settings.GlassUi)
        {
            name = await ShowPromptAsync("重命名歌单", playlist.Name);
        }
        else
        {
            var prompt = new PromptWindow("重命名歌单", playlist.Name) { Owner = this };
            if (prompt.ShowDialog() != true) return;
            name = prompt.Value;
        }
        if (name == null) return;
        _player.RenamePlaylist(playlist, name);
        RefreshPlaylists();
    }

    private void OnPlaylistChangeCover(object sender, RoutedEventArgs e)
    {
        if (lstPlaylists.SelectedItem is not Playlist playlist) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择封面图片",
            Filter = "图片|*.jpg;*.jpeg;*.png;*.webp;*.bmp",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        _player.SetPlaylistCover(playlist, dialog.FileName);
        RefreshPlaylists();
    }

    /// <summary>Drops entries whose file no longer exists (moved/deleted outside the app).</summary>
    private async void OnPlaylistCleanMissing(object sender, RoutedEventArgs e)
    {
        if (lstPlaylists.SelectedItem is not Playlist playlist) return;
        bool wasActive = ReferenceEquals(playlist, _player.PlaylistInView);
        int removed = _player.CleanMissing(playlist);
        RefreshPlaylists();
        txtViewSub.Text = removed > 0
            ? $"已从「{playlist.Name}」清掉 {removed} 个失效条目"
            : $"「{playlist.Name}」没有失效条目";
        if (removed > 0 && wasActive) await _player.ShowPlaylistAsync(playlist);
    }

    private void OnPlaylistDelete(object sender, RoutedEventArgs e)
    {
        if (lstPlaylists.SelectedItem is not Playlist playlist) return;
        if (MessageBox.Show(this, $"删除歌单「{playlist.Name}」？只删歌单，不动音频文件。",
                "删除歌单", MessageBoxButton.OKCancel, MessageBoxImage.Question) != MessageBoxResult.OK) return;
        _player.DeletePlaylist(playlist);
        RefreshPlaylists();
    }

    // ---------- removing a row (playlist entry / library path / scanned file) ----------
    private PlayerController.RemovedSong? _pendingRemoval;
    private DispatcherTimer? _undoTimer;
    private DispatcherTimer? _hideTimer;

    private void OnRowRemoveClick(object sender, RoutedEventArgs e)
    {
        e.Handled = true;                       // keep the click away from selection / double-click play
        if (sender is FrameworkElement { DataContext: Song song }) RemoveSong(song);
    }

    private void RemoveSong(Song song)
    {
        // Online rows are a search answer, not something that was ever added: dropping one only
        // affects the list on screen and must not touch the library or the hidden-files list.
        if (_player.IsOnlineView)
        {
            _player.Songs.Remove(song);
            ApplyFilter();
            bool empty = _player.Songs.Count == 0;
            emptyState.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            lstSongs.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            return;
        }
        string scope = _player.RemoveScopeText;
        var record = _player.RemoveSong(song);
        if (record == null) return;
        _pendingRemoval = record;
        ShowUndo($"{scope}《{song.DisplayTitle}》");
    }

    private void ShowUndo(string text)
    {
        txtUndo.Text = text;
        // Opacity is set outright rather than animated: a stalled render clock would otherwise
        // leave the bar invisible even though it is on screen.
        undoBar.BeginAnimation(UIElement.OpacityProperty, null);
        undoBar.Opacity = 1;
        undoBar.Visibility = Visibility.Visible;
        _undoTimer?.Stop();
        _undoTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(6) };
        _undoTimer.Tick += (_, _) =>
        {
            _undoTimer?.Stop();
            HideUndo();
        };
        _undoTimer.Start();
    }

    private void HideUndo()
    {
        _pendingRemoval = null;
        var fade = new DoubleAnimation(1, 0, TimeSpan.FromMilliseconds(200)) { FillBehavior = FillBehavior.Stop };
        undoBar.BeginAnimation(UIElement.OpacityProperty, fade);
        // A timer, not the animation's Completed event, guarantees the collapse: the animation
        // clock only advances while frames are actually being rendered.
        _hideTimer?.Stop();
        _hideTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(230) };
        _hideTimer.Tick += (_, _) =>
        {
            _hideTimer?.Stop();
            undoBar.BeginAnimation(UIElement.OpacityProperty, null);
            undoBar.Opacity = 0;
            undoBar.Visibility = Visibility.Collapsed;
        };
        _hideTimer.Start();
    }

    private void OnUndoClick(object sender, RoutedEventArgs e)
    {
        var record = _pendingRemoval;
        _undoTimer?.Stop();
        HideUndo();
        if (record != null) _player.RestoreRemoved(record);
    }

    private async void OnRestoreHiddenClick(object sender, RoutedEventArgs e)
    {
        int count = await _player.RestoreHiddenAsync();
        txtViewSub.Text = count > 0 ? $"已恢复 {count} 首被隐藏的曲目" : "没有被隐藏的曲目";
    }

    // ---------- row context menu ----------
    private void OnSongContextMenuOpening(object sender, ContextMenuEventArgs e)
    {
        var song = ItemUnder(Mouse.GetPosition(lstSongs));
        if (song == null)
        {
            e.Handled = true;                   // empty area: no menu
            return;
        }
        lstSongs.SelectedItem = song;
        miDownload.Visibility = song.Source == SongSource.Netease ? Visibility.Visible : Visibility.Collapsed;
        miSaveAs.Visibility = Visibility.Visible;
        miAddPlaylist.Visibility = Visibility.Visible;
    }

    /// <summary>「添加到歌单…」 opens a picker window: one row per playlist, no flooded menu and no
    /// submenu (the theme's MenuItem template had no submenu popup at all).
    /// With no playlists at all there is nothing to pick, and asking the user to choose "默认歌单"
    /// from a one-row list is a pointless extra click: that case creates it and adds straight away.</summary>
    private async void OnSongMenuAddToPlaylist(object sender, RoutedEventArgs e)
    {
        if (lstSongs.SelectedItem is not Song song) return;
        Playlist? target = null;
        if (_player.Playlists.Count > 0)
        {
            if (_settings.GlassUi)
            {
                target = await ShowPlaylistPickerAsync(song.DisplayTitle);
                if (target == null) return;
            }
            else
            {
                var picker = new PlaylistPickerWindow(song.DisplayTitle, _player.Playlists) { Owner = this };
                DebugLastPicker = picker;
                bool accepted = picker.ShowDialog() == true;
                DebugLastPicker = null;
                if (!accepted) return;
                target = picker.Selected;
            }
        }
        await AddSelectedToPlaylistAsync(target);
    }

    /// <summary>QA: the picker「添加到歌单…」just opened (null once it closed).</summary>
    internal PlaylistPickerWindow? DebugLastPicker { get; private set; }

    /// <summary>QA: playlist names as the sidebar sees them.</summary>
    internal string DebugPlaylistNames() =>
        _player.Playlists.Count == 0
            ? "(none)"
            : string.Join(", ", _player.Playlists.Select(p => $"{p.Name}:{p.Songs.Count}"));

    /// <summary>QA: run the row-context-menu handler without a mouse.</summary>
    internal void DebugOpenAddToPlaylist() => OnSongMenuAddToPlaylist(this, new RoutedEventArgs());

    /// <summary>Adds the selected row to a playlist. Local rows go straight in; a cloud row is saved
    /// to the download folder first and that file joins the playlist (playlists store file paths).</summary>
    private async Task<string> AddSelectedToPlaylistAsync(Playlist? target)
    {
        if (lstSongs.SelectedItem is not Song song) return "nothing selected";
        var totalClock = System.Diagnostics.Stopwatch.StartNew();
        long downloadMs = 0;
        // No playlists at all: make 默认歌单 right now, before the download below (which can take a
        // while or fail). "添加到歌单" with nothing to add to has to end in a playlist, not in a
        // message box telling the user to create one first.
        bool createdDefault = false;
        if (target == null && _player.Playlists.Count == 0)
        {
            target = _player.CreatePlaylist("默认歌单");
            createdDefault = true;
            RefreshPlaylists();
        }
        string? path = song.Source == SongSource.Local ? song.Path : null;
        if (path == null)
        {
            // Skip the download entirely when the target already holds this track (any format).
            var existing = target ?? _player.Playlists.FirstOrDefault(p => p.Name == "默认歌单");
            if (existing != null && _player.PlaylistHasNetease(existing, song.NeteaseId))
            {
                _player.SetNotice($"「{existing.Name}」里已有这首");
                return $"already in '{existing.Name}'";
            }
            // 本地已经有这首（任意文件夹：歌单里登记过的、曲库里的、下载目录里的）→ 直接挂那个文件，
            // 离线也能听，音质还是本地那份。
            var downloadClock = System.Diagnostics.Stopwatch.StartNew();
            path = _player.FindDownloadedPath(song.NeteaseId);
            downloadClock.Stop();
            downloadMs = downloadClock.ElapsedMilliseconds;
            if (path == null)
            {
                // 本地没有 → 只写歌单条目（id + 元数据），**不下载**。要听的时候才联网取流，
                // 这就是用户要的"等到播放时再缓存"。
                var (cloudPlaylist, cloudCreated) = AddCloudToPlaylist(song, target);
                RefreshPlaylists();
                bool cloudFresh = cloudCreated || createdDefault;
                _player.SetNotice($"已添加到「{cloudPlaylist.Name}」" + (cloudFresh ? "（新建）" : "") + " · 播放时联网");
                if (ReferenceEquals(_player.PlaylistInView, cloudPlaylist))
                    await _player.ShowPlaylistAsync(cloudPlaylist);
                LogAddTiming(song, null, downloadMs, totalClock.ElapsedMilliseconds, 1);
                return $"song='{song.DisplayTitle}' source={song.Source} target='{cloudPlaylist.Name}' " +
                       $"created={cloudFresh} added=1 entries={cloudPlaylist.Songs.Count} cloud={song.NeteaseId}";
            }
            _player.SetNotice($"本地已经有「{song.DisplayTitle}」，直接加入…");
        }

        var (playlist, created, added) = AddPathToPlaylist(path, target);
        RefreshPlaylists();
        bool fresh = created || createdDefault;
        _player.SetNotice(added > 0
            ? $"已添加到「{playlist.Name}」" + (fresh ? "（新建）" : "")
            : $"「{playlist.Name}」里已有这首");
        // Adding to the playlist that is open right now should show the new row immediately.
        if (added > 0 && ReferenceEquals(_player.PlaylistInView, playlist))
            await _player.ShowPlaylistAsync(playlist);
        LogAddTiming(song, path, downloadMs, totalClock.ElapsedMilliseconds, added);
        return $"song='{song.DisplayTitle}' source={song.Source} target='{playlist.Name}' " +
               $"created={fresh} added={added} entries={playlist.Songs.Count} file='{System.IO.Path.GetFileName(path)}'";
    }

    /// <summary>加一首歌的耗时写进 data\add.log：慢了能一眼看出是"下载"还是"界面"。</summary>
    private static void LogAddTiming(Song song, string? path, long downloadMs, long totalMs, int added)
    {
        try
        {
            var file = System.IO.Path.Combine(Services.AppPaths.DataDir, "add.log");
            System.IO.Directory.CreateDirectory(System.IO.Path.GetDirectoryName(file)!);
            System.IO.File.AppendAllText(file,
                $"{DateTime.Now:MM-dd HH:mm:ss} '{song.DisplayTitle}' id={song.NeteaseId} src={song.Source} " +
                $"lookup+download={downloadMs}ms total={totalMs}ms added={added} " +
                $"file='{System.IO.Path.GetFileName(path ?? "")}'{Environment.NewLine}");
        }
        catch { }
    }

    /// <summary>在线曲目只登记 id + 元数据，不下载。</summary>
    private (Playlist playlist, bool created) AddCloudToPlaylist(Song song, Playlist? target)
    {
        bool created = false;
        if (target == null)
        {
            target = _player.Playlists.FirstOrDefault(p => p.Name == "默认歌单");
            if (target == null)
            {
                target = _player.CreatePlaylist("默认歌单");
                created = true;
            }
        }
        _player.AddCloudToPlaylist(target, song);
        return (target, created);
    }

    /// <summary>Menu and QA share this: a null target means "默认歌单", created on demand.</summary>
    private (Playlist playlist, bool created, int added) AddPathToPlaylist(string path, Playlist? target)
    {
        bool created = false;
        if (target == null)
        {
            // Reuse an existing 默认歌单 rather than piling up duplicates if it is somehow not listed.
            target = _player.Playlists.FirstOrDefault(p => p.Name == "默认歌单");
            if (target == null)
            {
                target = _player.CreatePlaylist("默认歌单");
                created = true;
            }
        }
        int added = _player.AddToPlaylist(target, new[] { path });
        return (target, created, added);
    }

    private (Playlist playlist, bool created, int added) AddSongToPlaylist(Song song, Playlist? target) =>
        AddPathToPlaylist(song.Path, target);

    /// <summary>QA: run the add-to-playlist path without a mouse (selected row may be a cloud row).</summary>
    internal Task<string> DebugAddSelectedToPlaylist(string? playlistName) =>
        AddSelectedToPlaylistAsync(playlistName == null
            ? null
            : _player.Playlists.FirstOrDefault(p => p.Name == playlistName));

    /// <summary>QA: select a row by index (what a click would do).</summary>
    internal string DebugSelectRow(int index)
    {
        if (index < 0 || index >= _view.Count) return $"index {index} out of range (count={_view.Count})";
        lstSongs.SelectedItem = _view[index];
        return $"selected='{_view[index].DisplayTitle}' source={_view[index].Source}";
    }

    /// <summary>QA: run the add-to-playlist path without a mouse.</summary>
    internal string DebugAddToPlaylist(int songIndex, string? playlistName)
    {
        if (songIndex < 0 || songIndex >= _view.Count) return $"index {songIndex} out of range (count={_view.Count})";
        var song = _view[songIndex];
        var target = playlistName == null
            ? null
            : _player.Playlists.FirstOrDefault(p => p.Name == playlistName);
        var (playlist, created, added) = AddSongToPlaylist(song, target);
        RefreshPlaylists();
        return $"song='{song.DisplayTitle}' local={song.Source == SongSource.Local} " +
               $"target='{playlist.Name}' created={created} added={added} " +
               $"entries={playlist.Songs.Count} existing={playlist.ExistingCount} countText='{playlist.CountText}' " +
               $"playlists={_player.Playlists.Count}";
    }

    /// <summary>QA: what the playlist picker would list right now.</summary>
    internal string DebugAddPlaylistMenu()
    {
        var labels = _player.Playlists
            .OrderBy(p => p.Name, StringComparer.CurrentCulture)
            .Select(p => p.Name).ToList();
        return labels.Count == 0 ? "items=[默认歌单（新建）]" : $"items=[{string.Join(", ", labels)}]";
    }

    /// <summary>QA: open the row context menu so it can be screenshotted.</summary>
    internal string DebugOpenSongMenu()
    {
        var song = _view.FirstOrDefault();
        if (song == null) return "no rows";
        lstSongs.SelectedItem = song;
        miDownload.Visibility = song.Source == SongSource.Netease ? Visibility.Visible : Visibility.Collapsed;
        if (lstSongs.ContextMenu is not { } menu) return "no context menu";
        menu.PlacementTarget = lstSongs;
        menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Center;
        menu.IsOpen = true;
        return $"open song='{song.DisplayTitle}'";
    }

    /// <summary>QA: close the menu again.</summary>
    internal void DebugCloseSongMenu() => DebugCloseMenus();

    private async void OnSongMenuDownload(object sender, RoutedEventArgs e)
    {
        if (lstSongs.SelectedItem is Song song) await _player.DownloadSongAsync(song);
    }

    /// <summary>另存到…: a one-off copy into a folder the user picks, so a track can live somewhere
    /// other than the configured download folder. Cloud rows are downloaded straight into it.</summary>
    private async void OnSongMenuSaveAs(object sender, RoutedEventArgs e)
    {
        if (lstSongs.SelectedItem is not Song song) return;
        var folder = FolderPicker.Pick("另存到文件夹", _player.Settings.ResolvedDownloadFolder);
        if (string.IsNullOrWhiteSpace(folder)) return;

        if (song.Source == SongSource.Local)
        {
            var (ok, message) = CopySongWithSidecars(song.Path, folder!);
            _player.SetNotice(ok ? $"已另存到 {folder}：{message}" : "另存失败：" + message);
            return;
        }

        _player.SetNotice($"正在另存「{song.DisplayTitle}」…");
        var saved = await _player.SaveSongToAsync(song, folder!);
        _player.SetNotice(saved.Ok
            ? $"已另存到 {folder}：{System.IO.Path.GetFileName(saved.Saved)}"
            : "另存失败：" + (saved.Error ?? "未知原因"));
    }

    /// <summary>Copies an audio file plus its same-named .jpg/.lrc into <paramref name="folder"/>.</summary>
    private static (bool ok, string message) CopySongWithSidecars(string source, string folder)
    {
        try
        {
            System.IO.Directory.CreateDirectory(folder);
            var target = UniquePath(folder, System.IO.Path.GetFileName(source));
            System.IO.File.Copy(source, target, false);
            foreach (var ext in new[] { ".jpg", ".lrc" })
            {
                var sidecar = System.IO.Path.ChangeExtension(source, ext);
                if (System.IO.File.Exists(sidecar))
                    System.IO.File.Copy(sidecar, System.IO.Path.ChangeExtension(target, ext), true);
            }
            return (true, System.IO.Path.GetFileName(target));
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }
    }

    private static string UniquePath(string folder, string name)
    {
        var path = System.IO.Path.Combine(folder, name);
        for (int i = 2; System.IO.File.Exists(path); i++)
            path = System.IO.Path.Combine(folder,
                System.IO.Path.GetFileNameWithoutExtension(name) + $" ({i})" + System.IO.Path.GetExtension(name));
        return path;
    }

    private void OnSongMenuPlay(object sender, RoutedEventArgs e)
    {
        if (lstSongs.SelectedItem is Song song) _ = _player.PlayAsync(song);
    }

    private void OnSongMenuRemove(object sender, RoutedEventArgs e)
    {
        if (lstSongs.SelectedItem is Song song) RemoveSong(song);
    }

    private void OnSongMenuReveal(object sender, RoutedEventArgs e)
    {
        if (lstSongs.SelectedItem is not Song { Source: SongSource.Local } song) return;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("explorer.exe",
                $"/select,\"{song.Path}\"") { UseShellExecute = true });
        }
        catch { }
    }

    private void OnSongMenuCopy(object sender, RoutedEventArgs e)
    {
        if (lstSongs.SelectedItem is not Song song) return;
        try { Clipboard.SetText($"{song.DisplayTitle} - {song.DisplayArtist}"); } catch { }
    }

    // ---------- play mode ----------
    private void OnPlayModeClick(object sender, RoutedEventArgs e)
    {
        _player.ToggleMode();
        UpdatePlayModeUi();
    }

    private void UpdatePlayModeUi()
    {
        bool repeat = _player.Mode == PlayMode.RepeatOne;
        txtPlayMode.Text = repeat ? "单曲循环" : "顺序播放";
        txtPlayModeIcon.Text = repeat ? "↻" : "⇉";
        txtPlayModeIcon.Foreground = repeat
            ? (System.Windows.Media.Brush)FindResource("AccentBrush")
            : (System.Windows.Media.Brush)FindResource("TextDimBrush");
    }

    // ---------- drag to reorder: lift the row, open a 2/3-row gap at the target ----------
    private Point _dragStart;
    private Song? _dragSong;
    private Grid? _ghost;
    private TranslateTransform? _ghostShift;
    private ImageBrush? _ghostBackdropBrush;
    private Rect _ghostBackdropRegion;
    private BitmapSource? _ghostBackdropCache;
    private string _ghostBackdropCacheKey = "";
    private DispatcherTimer? _ghostBackdropWarmTimer;
    private Point _ghostRootBase;
    private Point _listToDragLayer;
    private bool _dropAnimating;
    private ListBoxItem? _sourceItem;
    private double _gapOpen;
    private double _rowHeight = 57;
    private double _grabOffsetY;
    private int _insertIndex = -1;
    private int _dragFromIndex = -1;

    private void OnSongDragStart(object sender, MouseButtonEventArgs e)
    {
        if (_dropAnimating) { _dragSong = null; return; }
        _dragStart = e.GetPosition(lstSongs);
        _dragSong = ItemUnder(_dragStart);
        if (_dragSong == null) return;
        if (lstSongs.ItemContainerGenerator.ContainerFromItem(_dragSong) is ListBoxItem item)
            _grabOffsetY = _dragStart.Y - item.TranslatePoint(new Point(0, 0), lstSongs).Y;
    }

    private void OnSongDragMove(object sender, MouseEventArgs e)
    {
        if (_dropAnimating || e.LeftButton != MouseButtonState.Pressed || _dragSong == null) return;
        var position = e.GetPosition(lstSongs);
        if (Math.Abs(position.Y - _dragStart.Y) < 6 && Math.Abs(position.X - _dragStart.X) < 6) return;

        var song = _dragSong;
        _dragSong = null;
        BeginDrag(song);
        var effect = DragDropEffects.None;
        try
        {
            effect = DragDrop.DoDragDrop(lstSongs, song, DragDropEffects.Move);
        }
        finally
        {
            // 取消（Esc / 松到窗口外）时 effect 是 None：这时不能按最后悬停的槽位重排，
            // 只能把被抬起的行原样放回去。
            EndDrag(song, effect);
        }
    }

    /// <summary>
    /// Lifts the row out of the list as a live copy of the same item template (not a resampled
    /// screenshot): it keeps the row's own text, padding and colors. The source slot stays reserved
    /// as the placeholder gap, so the rows below do not jump up as if the song had been deleted.
    /// </summary>
    private void BeginDrag(Song song)
    {
        if (lstSongs.ItemContainerGenerator.ContainerFromItem(song) is not ListBoxItem item) return;
        _rowHeight = item.ActualHeight > 4 ? item.ActualHeight : 57;
        _dragFromIndex = _view.IndexOf(song);
        _insertIndex = _dragFromIndex;
        _gapOpen = 0;

        double cardWidth = Math.Max(1, item.ActualWidth);
        double cardHeight = Math.Max(1, item.ActualHeight);
        _listToDragLayer = lstSongs.TranslatePoint(new Point(0, 0), dragLayer);
        var originInLayer = item.TranslatePoint(new Point(0, 0), dragLayer);
        var layerOriginInRoot = dragLayer.TranslatePoint(new Point(0, 0), rootGrid);
        _ghostBackdropRegion = new Rect(layerOriginInRoot.X, layerOriginInRoot.Y,
            dragLayer.ActualWidth, dragLayer.ActualHeight);
        var windowBackground = GetGhostBackdrop(_ghostBackdropRegion);
        _ghostRootBase = dragLayer.TranslatePoint(new Point(originInLayer.X, originInLayer.Y), rootGrid);

        // No shadow substrate: its black fill (and the thin 1px edge that escaped around the
        // background crop) was the line that appeared above and to the left of the floating row.
        var ghost = new Grid
        {
            Width = cardWidth,
            Height = cardHeight,
            IsHitTestVisible = false,
            SnapsToDevicePixels = true,
        };

        // The dragged row needs an opaque surface or the rows underneath show through the text.
        // Use the window's own theme backdrop crop (not a newly invented card colour): the crop
        // follows the ghost, so it always matches the background that would be behind the row and
        // hides the rows underneath cleanly. The row content itself stays a live, unblurred visual.
        if (windowBackground != null)
        {
            var backdropBrush = new ImageBrush(windowBackground)
            {
                Stretch = Stretch.Fill,
                ViewboxUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(_ghostRootBase.X - _ghostBackdropRegion.X,
                    _ghostRootBase.Y - _ghostBackdropRegion.Y, cardWidth, cardHeight),
                TileMode = TileMode.None,
            };
            _ghostBackdropBrush = backdropBrush;
            ghost.Children.Add(new Rectangle
            {
                Width = cardWidth,
                Height = cardHeight,
                Fill = backdropBrush,
                IsHitTestVisible = false,
                SnapsToDevicePixels = true,
            });
            RenderOptions.SetBitmapScalingMode(ghost.Children[^1], BitmapScalingMode.Linear);
        }

        var rowClone = new ListBoxItem
        {
            Content = song,
            ContentTemplate = lstSongs.ItemTemplate,
            ContentTemplateSelector = lstSongs.ItemTemplateSelector,
            Width = cardWidth,
            Height = cardHeight,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            IsHitTestVisible = false,
            Focusable = false,
            SnapsToDevicePixels = true,
        };
        if (lstSongs.ItemContainerStyle != null) rowClone.Style = lstSongs.ItemContainerStyle;
        ghost.Children.Add(rowClone);

        dragLayer.Children.Add(ghost);
        Canvas.SetLeft(ghost, originInLayer.X);
        Canvas.SetTop(ghost, originInLayer.Y);

        _ghost = ghost;
        _ghostShift = new TranslateTransform();
        ghost.RenderTransform = _ghostShift;
        _ghostTop = originInLayer.Y;

        // No opacity/scale animation on the lifted row: the row is either exactly the source row
        // or it is not. Keep the slot as Hidden so its height remains in the layout: rows below
        // must stay put until the gap actually moves to the pointer.
        _sourceItem = item;
        if (item.RenderTransform is TranslateTransform leftover)
            leftover.BeginAnimation(TranslateTransform.YProperty, null);
        item.RenderTransform = Transform.Identity;
        item.Visibility = Visibility.Hidden;
        OpenGap(_dragFromIndex);
    }

    /// <summary>
    /// A snapshot of only the window's background layers (window wash + theme backdrop + colour
    /// layer), at device resolution. It is the surface under the floating row, so the row never
    /// paints a foreign solid card colour and never lets the rows underneath show through its text.
    /// The crop is moved with the ghost to stay aligned with the window background.
    /// </summary>
    private string GhostBackdropKey(Rect region)
    {
        var source = themeImage.Source as BitmapSource;
        string sourceKey = source == null
            ? "none"
            : $"{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(source)}:{source.PixelWidth}x{source.PixelHeight}";
        string windowKey = Background == null
            ? "none"
            : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(Background).ToString();
        return $"{region.X:0.##},{region.Y:0.##},{region.Width:0.##},{region.Height:0.##}|" +
               $"{rootGrid.ActualWidth:0.##}x{rootGrid.ActualHeight:0.##}|" +
               $"{themeBackdrop.Opacity:0.###}|{themeScrim?.Opacity ?? 0:0.###}|{EffectiveBackdropBlur():0.##}|" +
               $"{themeImage.Visibility}|{themeImage.ActualWidth:0.##}x{themeImage.ActualHeight:0.##}|" +
               $"{themeBackdrop.Visibility}|{surfaceLayer.Visibility}|{sourceKey}|{windowKey}|" +
               $"{_settings.ThemeImage}|{_settings.ThemeSurface}|{_settings.SurfaceOpacity}|" +
               $"{_settings.ThemeOpacity}|{_settings.ThemeScrim}|{_settings.ThemeBlur}|{_settings.SurfaceBlur}";
    }

    private BitmapSource? GetGhostBackdrop(Rect region)
    {
        string key = GhostBackdropKey(region);
        if (_ghostBackdropCache != null && _ghostBackdropCacheKey == key)
            return _ghostBackdropCache;

        // First drag after a theme/cover/window change: fill the cache synchronously. The normal path
        // is PrewarmGhostBackdrop(), so this fallback only runs if the user beats the idle timer.
        var bitmap = CaptureWindowBackground(region);
        if (bitmap != null)
        {
            _ghostBackdropCache = bitmap;
            _ghostBackdropCacheKey = key;
        }
        return bitmap;
    }

    /// <summary>Rebuild the ghost-backdrop crop when the UI is idle. Capturing a theme backdrop is a
    /// software RenderTargetBitmap pass (~160ms here), so doing it on drag-start makes the drag feel
    /// stuck before it begins. Prewarming moves that cost off the interaction path.</summary>
    private void ScheduleGhostBackdropPrewarm()
    {
        if (!IsLoaded) return;
        if (_ghostBackdropWarmTimer == null)
        {
            _ghostBackdropWarmTimer = new DispatcherTimer(DispatcherPriority.Background)
            {
                Interval = TimeSpan.FromMilliseconds(280),
            };
            _ghostBackdropWarmTimer.Tick += (_, _) =>
            {
                _ghostBackdropWarmTimer?.Stop();
                PrewarmGhostBackdrop();
            };
        }
        _ghostBackdropWarmTimer.Stop();
        _ghostBackdropWarmTimer.Start();
    }

    private void PrewarmGhostBackdrop()
    {
        if (!IsLoaded || _ghost != null || _dropAnimating || !IsVisible ||
            WindowState == WindowState.Minimized)
            return;
        if (playerPage.Visibility == Visibility.Visible || themeBackdrop.Visibility != Visibility.Visible)
            return;
        var origin = dragLayer.TranslatePoint(new Point(0, 0), rootGrid);
        if (dragLayer.ActualWidth < 4 || dragLayer.ActualHeight < 4) return;
        var region = new Rect(origin.X, origin.Y, dragLayer.ActualWidth, dragLayer.ActualHeight);
        string key = GhostBackdropKey(region);
        if (_ghostBackdropCache != null && _ghostBackdropCacheKey == key) return;

        var bitmap = CaptureWindowBackground(region);
        if (bitmap != null)
        {
            _ghostBackdropCache = bitmap;
            _ghostBackdropCacheKey = key;
        }
    }

    private BitmapSource? CaptureWindowBackground(Rect region)
    {
        double w = rootGrid.ActualWidth;
        double h = rootGrid.ActualHeight;
        if (w < 4 || h < 4 || region.Width < 4 || region.Height < 4) return null;

        // The row only needs a crop of the already-blurred backdrop, so render the list's own
        // rectangle at half resolution. That is visually indistinguishable behind a 18-60px blur.
        const double sampleScale = 0.5;
        var dpi = VisualTreeHelper.GetDpi(rootGrid);
        int pw = Math.Max(1, (int)Math.Round(region.Width * dpi.DpiScaleX * sampleScale));
        int ph = Math.Max(1, (int)Math.Round(region.Height * dpi.DpiScaleY * sampleScale));

        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            dc.PushTransform(new TranslateTransform(-region.X, -region.Y));
            if (Background is Brush windowBrush)
                dc.DrawRectangle(windowBrush, null, new Rect(0, 0, w, h));

            void DrawLayer(FrameworkElement layer)
            {
                if (!layer.IsVisible || layer.ActualWidth < 1 || layer.ActualHeight < 1) return;
                var origin = layer.TranslatePoint(new Point(0, 0), rootGrid);
                var brush = new VisualBrush(layer)
                {
                    Stretch = Stretch.None,
                    AlignmentX = AlignmentX.Left,
                    AlignmentY = AlignmentY.Top,
                };
                dc.DrawRectangle(brush, null,
                    new Rect(origin.X, origin.Y, layer.ActualWidth, layer.ActualHeight));
            }

            DrawLayer(themeBackdrop);
            DrawLayer(surfaceLayer);
            dc.Pop();
        }

        var bitmap = new RenderTargetBitmap(pw, ph,
            96 * dpi.DpiScaleX * sampleScale, 96 * dpi.DpiScaleY * sampleScale,
            PixelFormats.Pbgra32);
        bitmap.Render(visual);
        bitmap.Freeze();
        return bitmap;
    }

    private void EndDrag(Song song, DragDropEffects effect = DragDropEffects.Move)
    {
        int from = _view.IndexOf(song);
        int to = effect == DragDropEffects.None ? -1 : _insertIndex;
        _insertIndex = -1;

        // Capture where the rows are *visually* right now (including the open gap). The drop path
        // closes the gap and commits the order immediately, then turns those old positions into
        // inverse transforms so every row animates once to its final place, together with the ghost.
        var before = CaptureItemOffsets();
        StartFrameMonitor(700);

        if (_ghost != null)
        {
            BeginDropAnimation(song, from, to, before);
            return;
        }

        FinishDrag(song, from, to);
        AnimateReorder(before, 210);
    }

    /// <summary>
    /// The ghost and the rows share one landing clock. The order is committed before the first frame
    /// (synchronously, with the source slot reserved via Hidden), so the rows can FLIP directly from
    /// their pre-drop positions to the final layout without a second motion after the card lands.
    /// </summary>
    private void BeginDropAnimation(Song song, int from, int to, Dictionary<Song, double> before)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();
        _dropAnimating = true;

        int count = _view.Count;
        int finalIndex = from;
        bool moved = false;
        if (to >= 0 && from >= 0 && count > 0)
        {
            finalIndex = FinalIndexForSlot(to, from);
            moved = finalIndex != from;
        }

        // Kill the gap transforms (and any drag-start FLIP) before the final layout is measured.
        ResetRowTransforms();
        _gapOpen = 0;

        var source = _sourceItem;
        if (source != null)
        {
            source.RenderTransform = Transform.Identity;
            // Hidden, not Collapsed: it must keep its final row height while the ghost is flying,
            // otherwise the list closes one more row and the ghost has to land on a moving target.
            source.Visibility = Visibility.Hidden;
        }

        if (moved)
        {
            _view.Move(from, finalIndex);
            RenumberView();
        }

        // Force the final base positions now. The existing row positions are already captured in
        // `before`; no intermediate frame is painted between this layout pass and the FLIP setup.
        lstSongs.UpdateLayout();
        var sourceContainer = lstSongs.ItemContainerGenerator.ContainerFromItem(song) as ListBoxItem;
        if (sourceContainer == null && source != null && ReferenceEquals(source.DataContext, song))
            sourceContainer = source;
        if (sourceContainer != null)
        {
            sourceContainer.RenderTransform = Transform.Identity;
            sourceContainer.Visibility = Visibility.Hidden;
        }
        _sourceItem = sourceContainer;

        AnimateRowsFromOffsets(before, 180, song);

        double target = GhostSlotTopForFinal(song, sourceContainer);
        if (double.IsNaN(target) || target < 0) target = _ghostTop;

        if (_ghost == null || _ghostShift == null)
        {
            LandDrop(song, from, finalIndex, moved, clock, true);
            return;
        }

        double baseTop = Canvas.GetTop(_ghost);
        if (double.IsNaN(baseTop)) baseTop = _ghostTop;
        double ghostShiftTarget = target - baseTop;
        var glide = new DoubleAnimation(_ghostShift.Y, ghostShiftTarget,
            new Duration(TimeSpan.FromMilliseconds(180)))
        {
            EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
        };

        // Keep the background crop registered to the window for the whole flight as well.
        if (_ghostBackdropBrush != null)
        {
            var fromRect = _ghostBackdropBrush.Viewbox;
            var toRect = new Rect(fromRect.X,
                _ghostRootBase.Y + ghostShiftTarget - _ghostBackdropRegion.Y,
                fromRect.Width, fromRect.Height);
            var backdropGlide = new RectAnimation(fromRect, toRect,
                new Duration(TimeSpan.FromMilliseconds(180)))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            _ghostBackdropBrush.BeginAnimation(ImageBrush.ViewboxProperty, backdropGlide,
                HandoffBehavior.SnapshotAndReplace);
        }

        bool landed = false;
        DispatcherTimer? guard = null;
        void Land(bool force)
        {
            if (landed) return;
            landed = true;
            guard?.Stop();
            LandDrop(song, from, finalIndex, moved, clock, force);
        }

        glide.Completed += (_, _) => Land(false);
        _ghostShift.BeginAnimation(TranslateTransform.YProperty, glide, HandoffBehavior.SnapshotAndReplace);

        // The animation clock can be stopped by an occluded/minimised window. Never leave the
        // source row Hidden forever if neither Completed nor the clock fires.
        guard = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(420),
        };
        guard.Tick += (_, _) => Land(true);
        guard.Start();
    }

    /// <summary>Land the ghost on the final slot: reveal the real row, remove the floating copy, and
    /// publish the committed order once the animation is visually done. The background dispatcher
    /// write is intentionally after landing so it cannot stutter the flight.</summary>
    private void LandDrop(Song song, int from, int finalIndex, bool moved,
        System.Diagnostics.Stopwatch clock, bool force)
    {
        var source = _sourceItem;
        if (source != null)
        {
            if (source.RenderTransform is TranslateTransform shift)
            {
                shift.BeginAnimation(TranslateTransform.YProperty, null);
                shift.Y = 0;
            }
            source.RenderTransform = Transform.Identity;
            source.Visibility = Visibility.Visible;
        }
        _sourceItem = null;
        _dragFromIndex = -1;

        if (_ghostShift != null)
            _ghostShift.BeginAnimation(TranslateTransform.YProperty, null);
        _ghostShift = null;
        if (_ghostBackdropBrush != null)
            _ghostBackdropBrush.BeginAnimation(ImageBrush.ViewboxProperty, null);
        _ghostBackdropBrush = null;
        if (_ghost != null)
        {
            if (dragLayer.Children.Contains(_ghost)) dragLayer.Children.Remove(_ghost);
            _ghost = null;
        }

        // Fallback: if the animation clock never reached the end, put every row back in its final
        // resting position rather than leaving the FLIP offsets frozen.
        if (force) ResetRowTransforms();
        EnsureAllRowsVisible();
        _lastDropMs = clock.Elapsed.TotalMilliseconds;

        Dispatcher.BeginInvoke(new Action(() =>
        {
            if (moved)
            {
                _player.SetOrder(_view);
                if (Environment.GetEnvironmentVariable("LYRIC_DROP_LOG") == "1")
                {
                    try
                    {
                        System.IO.File.AppendAllText(System.IO.Path.Combine(AppPaths.DataDir, "drop.log"),
                            $"from={from} to={finalIndex} dragged={song.DisplayTitle}\n" +
                            $"  view=[{string.Join(",", _view.Select(s => s.DisplayTitle))}]\n" +
                            $"  model=[{string.Join(",", _player.Songs.Select(s => s.DisplayTitle))}]\n");
                    }
                    catch { }
                }
            }
            UpdateListFooter();
            _dropAnimating = false;
        }), DispatcherPriority.Background);
    }

    private void AnimateRowsFromOffsets(Dictionary<Song, double> before, int ms, Song movedSong)
    {
        foreach (var (song, oldY) in before)
        {
            if (ReferenceEquals(song, movedSong)) continue;
            if (lstSongs.ItemContainerGenerator.ContainerFromItem(song) is not ListBoxItem item) continue;
            if (item.Visibility != Visibility.Visible) continue;
            double newY = item.TranslatePoint(new Point(0, 0), lstSongs).Y;
            double delta = oldY - newY;
            if (Math.Abs(delta) < 0.5) continue;

            var slide = new TranslateTransform(0, delta);
            item.RenderTransform = slide;
            var animation = new DoubleAnimation(delta, 0, new Duration(TimeSpan.FromMilliseconds(ms)))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            animation.Completed += (_, _) =>
            {
                slide.BeginAnimation(TranslateTransform.YProperty, null);
                if (ReferenceEquals(item.RenderTransform, slide)) item.RenderTransform = Transform.Identity;
            };
            slide.BeginAnimation(TranslateTransform.YProperty, animation, HandoffBehavior.SnapshotAndReplace);
        }
    }

    private void ResetRowTransforms()
    {
        foreach (var song in _view)
        {
            if (lstSongs.ItemContainerGenerator.ContainerFromItem(song) is not ListBoxItem item) continue;
            if (item.RenderTransform is TranslateTransform shift)
                shift.BeginAnimation(TranslateTransform.YProperty, null);
            item.RenderTransform = Transform.Identity;
        }
        _gapOpen = 0;
    }

    /// <summary>Safety net for recycled containers: no song row may stay Hidden/Collapsed after a
    /// drag, including the source row if its container was re-created by the layout pass.</summary>
    private void EnsureAllRowsVisible()
    {
        foreach (var song in _view)
        {
            if (lstSongs.ItemContainerGenerator.ContainerFromItem(song) is ListBoxItem item &&
                item.Visibility != Visibility.Visible)
                item.Visibility = Visibility.Visible;
        }
    }

    private double GhostSlotTopForFinal(Song song, ListBoxItem? source)
    {
        if (source == null) return -1;
        double top = source.TranslatePoint(new Point(0, 0), lstSongs).Y;
        return top + _listToDragLayer.Y;
    }

    private double _lastDropMs;

    private void FinishDrag(Song song, int from, int to)
    {
        var clock = System.Diagnostics.Stopwatch.StartNew();

        // 抬起的行是先隐藏再腾出空位的。如果这次拖动没有改变顺序（原地放下、拖到列表下方的空白、
        // 或者中途取消），`Move` 不会发生，容器也不会被重建，Visibility 就永远停在 Collapsed
        // —— 歌直接从列表里消失。恢复可见性必须在这里，而且要早于 CloseGap。
        if (_sourceItem != null)
        {
            _sourceItem.Visibility = Visibility.Visible;
            if (_sourceItem.RenderTransform is TranslateTransform leftover)
            {
                leftover.BeginAnimation(TranslateTransform.YProperty, null);
                leftover.Y = 0;
            }
            _sourceItem = null;
        }

        CloseGap(0);
        if (from >= 0 && to >= 0)
        {
            // `to` is an insertion slot in 0..Count; removing the dragged row first shifts every
            // later slot down by one, then clamp into the real index range.
            if (from < to) to--;
            to = Math.Clamp(to, 0, Math.Max(0, _view.Count - 1));
            if (to != from)
            {
                _view.Move(from, to);
                _player.SetOrder(_view);
            }
        }

        if (_ghost != null)
        {
            dragLayer.Children.Remove(_ghost);
            _ghost = null;
        }
        _sourceItem = null;
        _dragFromIndex = -1;

        // No rebuild: the ObservableCollection move already moved the container, and re-creating every
        // row (templates, cover bitmaps) cost ~27 ms on the landing frame.
        RenumberView();
        UpdateListFooter();
        _lastDropMs = clock.Elapsed.TotalMilliseconds;

        // The order is only a convenience for the next start: saving it (a synchronous JSON write)
        // on the landing frame was the hitch the user felt after every drop.
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _player.PersistOrder();
            if (Environment.GetEnvironmentVariable("LYRIC_DROP_LOG") == "1")
            {
                try
                {
                    System.IO.File.AppendAllText(System.IO.Path.Combine(AppPaths.DataDir, "drop.log"),
                        $"from={from} to={to} dragged={song.DisplayTitle}\n" +
                        $"  view=[{string.Join(",", _view.Select(s => s.DisplayTitle))}]\n" +
                        $"  model=[{string.Join(",", _player.Songs.Select(s => s.DisplayTitle))}]\n");
                }
                catch { }
            }
        }), DispatcherPriority.Background);
    }

    private double _ghostTop;

    /// <summary>Moves the lifted live row via a render transform (not layout) and remembers where it
    /// is. Coordinates are drag-layer coordinates; the caller converts from the list's coordinates.</summary>
    private void MoveGhost(double topInDragLayer)
    {
        _ghostTop = Math.Clamp(topInDragLayer, 0,
            Math.Max(0, dragLayer.ActualHeight - (_ghost?.Height ?? 0)));
        if (_ghost != null && _ghostShift != null)
        {
            _ghostShift.Y = _ghostTop - Canvas.GetTop(_ghost);
            // The backdrop crop must stay registered to the window background while the ghost moves.
            if (_ghostBackdropBrush != null)
                _ghostBackdropBrush.Viewbox = new Rect(
                    _ghostRootBase.X - _ghostBackdropRegion.X,
                    _ghostRootBase.Y + _ghostShift.Y - _ghostBackdropRegion.Y,
                    _ghostBackdropBrush.Viewbox.Width, _ghostBackdropBrush.Viewbox.Height);
        }
    }

    private void OnSongDragOver(object sender, DragEventArgs e)
    {
        bool dragging = e.Data.GetDataPresent(typeof(Song));
        e.Effects = dragging ? DragDropEffects.Move : DragDropEffects.None;
        if (!dragging || _ghost == null || e.Data.GetData(typeof(Song)) is not Song dragged) { e.Handled = true; return; }

        var position = e.GetPosition(lstSongs);
        MoveGhost(_listToDragLayer.Y + position.Y - _grabOffsetY);

        int target = FindInsertIndex(position, dragged);
        if (target != _insertIndex)
        {
            _insertIndex = target;
            OpenGap(target);
        }
        e.Handled = true;
    }

    private void OnSongDrop(object sender, DragEventArgs e) => e.Handled = true;

    /// <summary>QA: lifts the first row and opens a gap at the third slot, ready for a drop.</summary>
    internal void PrepareDropForQa(double pointerY)
    {
        if (_view.Count < 3) return;
        BeginDrag(_view[0]);
        Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        if (_ghost != null)
        {
            MoveGhost(_listToDragLayer.Y + pointerY - _grabOffsetY);
        }
        _insertIndex = _view.Count;   // trailing slot
        OpenGap(_view.Count);
    }

    /// <summary>QA: runs the exact drop path from code so frames can be captured around it.</summary>
    internal string SimulateDropForQa()
    {
        if (_sourceItem == null) return "no-source";
        var song = _sourceItem.DataContext as Song;
        if (song == null) return "no-datacontext";
        EndDrag(song);
        return "enddrag";
    }

    /// <summary>QA: lift row <paramref name="index"/> and leave the insertion slot at
    /// <paramref name="slot"/>, so drops that do not change the order can be exercised.</summary>
    internal void PrepareDropAtForQa(int index, int slot)
    {
        if (index < 0 || index >= _view.Count) return;
        BeginDrag(_view[index]);
        Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        _insertIndex = slot;
        OpenGap(slot);
    }

    /// <summary>QA: drop as if the drag had been cancelled (Esc / released outside the window).</summary>
    internal void SimulateDropCancelForQa()
    {
        if (_sourceItem?.DataContext is not Song song) return;
        EndDrag(song, DragDropEffects.None);
    }

    internal string DebugOrder() => string.Join(" | ", _view.Select(s => s.DisplayTitle));

    /// <summary>
    /// First row whose vertical centre is below the cursor becomes the insertion slot. The hit test
    /// deliberately ignores the animated gap offsets: otherwise the rows we just moved would feed
    /// back into the hit test and make the gap chase itself. Do not snap back to the previous slot
    /// when the cursor is merely near a row centre: that previous "hysteresis" could keep the gap
    /// at the source while the floating row had already moved many rows away, which is what made
    /// the lower rows overlap during fast drags.
    /// </summary>
    private int FindInsertIndex(Point position, Song dragged)
    {
        int raw = _view.Count;

        for (int i = 0; i < _view.Count; i++)
        {
            var song = _view[i];
            if (ReferenceEquals(song, dragged)) continue;
            if (lstSongs.ItemContainerGenerator.ContainerFromItem(song) is not ListBoxItem container) continue;
            if (container.Visibility != Visibility.Visible) continue;

            double top = container.TranslatePoint(new Point(0, 0), lstSongs).Y;
            if (container.RenderTransform is TranslateTransform shift) top -= shift.Y;
            double centre = top + container.ActualHeight / 2;
            if (raw == _view.Count && position.Y < centre) raw = i;
        }

        return raw;
    }

    /// <summary>
    /// Opens the drop slot by pushing the rows below it down with a RenderTransform. Animating Margin
    /// (what this used to do) forces a full list layout on every DragOver, which is where the frame
    /// time and the hitch at the release came from — a transform only re-composites.
    /// </summary>
    private int FinalIndexForSlot(int slot, int from)
    {
        if (_view.Count == 0 || from < 0) return 0;
        int final = slot;
        if (from < final) final--;
        return Math.Clamp(final, 0, _view.Count - 1);
    }

    /// <summary>
    /// Moves the placeholder gap to the slot during the drag. The source container stays Hidden at
    /// its original layout position; rows between it and the destination shift by exactly one row,
    /// so the source slot is filled by the next row while the new slot opens. There is always
    /// exactly one gap, never a removed source slot plus a second opened gap.
    /// </summary>
    private void OpenGap(int index)
    {
        if (_dragFromIndex < 0 || _view.Count == 0) return;
        double gap = Math.Max(_rowHeight, 20);
        int slot = Math.Clamp(index, 0, _view.Count);
        int finalIndex = FinalIndexForSlot(slot, _dragFromIndex);

        for (int i = 0; i < _view.Count; i++)
        {
            if (lstSongs.ItemContainerGenerator.ContainerFromItem(_view[i]) is not ListBoxItem item) continue;
            if (ReferenceEquals(item, _sourceItem)) continue;

            double target = 0;
            if (finalIndex > _dragFromIndex && i > _dragFromIndex && i <= finalIndex)
                target = -gap;
            else if (finalIndex < _dragFromIndex && i >= finalIndex && i < _dragFromIndex)
                target = gap;

            // The floating row is allowed to pass over rows that are still easing into place; that
            // is what makes the list feel like it is physically making room instead of teleporting.
            Slide(item, target, 150);
        }
        _gapOpen = gap;
    }

    private void CloseGap(int ms)
    {
        if (_gapOpen <= 0) return;
        _gapOpen = 0;
        foreach (var song in _view)
        {
            if (lstSongs.ItemContainerGenerator.ContainerFromItem(song) is not ListBoxItem item) continue;
            if (ReferenceEquals(item, _sourceItem)) continue;
            Slide(item, 0, ms);
        }
    }

    /// <summary>Transform-only row offset: no layout pass, so it never costs a frame.</summary>
    private static void Slide(ListBoxItem item, double offset, int ms)
    {
        var transform = item.RenderTransform as TranslateTransform;
        if (transform == null)
        {
            transform = new TranslateTransform();
            item.RenderTransform = transform;
        }
        if (ms <= 0)
        {
            transform.BeginAnimation(TranslateTransform.YProperty, null);
            transform.Y = offset;
            return;
        }
        // SnapshotAndReplace makes a rapid target change continue from the row's current visual
        // offset instead of restarting from its base position. That is the whole difference between
        // a smooth retarget and a visible twitch when the pointer crosses several rows quickly.
        transform.BeginAnimation(TranslateTransform.YProperty,
            new DoubleAnimation(offset, TimeSpan.FromMilliseconds(ms))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            }, HandoffBehavior.SnapshotAndReplace);
    }

    private Dictionary<Song, double> CaptureItemOffsets()
    {
        var map = new Dictionary<Song, double>();
        foreach (var song in _view)
        {
            if (lstSongs.ItemContainerGenerator.ContainerFromItem(song) is ListBoxItem item)
                map[song] = item.TranslatePoint(new Point(0, 0), lstSongs).Y;
        }
        return map;
    }

    /// <summary>
    /// FLIP transition: each row starts at its previous offset and eases to zero, so rows slide past
    /// each other instead of teleporting.
    /// </summary>
    private void AnimateReorder(Dictionary<Song, double> before, int durationMs = 260)
    {
        Dispatcher.BeginInvoke(new Action(() =>
        {
            // A very fast drop can commit before this deferred drag-start pass runs; the drop owns
            // the row transforms now, so a stale pass must not restart them.
            if (_dropAnimating) return;
            foreach (var (song, oldY) in before)
            {
                if (lstSongs.ItemContainerGenerator.ContainerFromItem(song) is not ListBoxItem item) continue;
                if (item.Visibility != Visibility.Visible) continue;   // the lifted source row stays out
                double newY = item.TranslatePoint(new Point(0, 0), lstSongs).Y;
                double delta = oldY - newY;
                if (Math.Abs(delta) < 0.5) continue;
                if (item.Opacity < 0.5) continue;      // the dragged placeholder stays put

                var slide = new TranslateTransform(0, delta);
                item.RenderTransform = slide;
                var animation = new DoubleAnimation(delta, 0, TimeSpan.FromMilliseconds(durationMs))
                {
                    EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                };
                animation.Completed += (_, _) =>
                {
                    slide.BeginAnimation(TranslateTransform.YProperty, null);
                    item.RenderTransform = Transform.Identity;
                };
                slide.BeginAnimation(TranslateTransform.YProperty, animation);
            }
        }), DispatcherPriority.Render);
    }

    private double _dragScrollOffset()
    {
        var viewer = DescendantScrollViewer(lstSongs);
        return viewer?.VerticalOffset ?? 0;
    }

    private static ScrollViewer? DescendantScrollViewer(DependencyObject root)
    {
        int count = System.Windows.Media.VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(root, i);
            if (child is ScrollViewer viewer) return viewer;
            var nested = DescendantScrollViewer(child);
            if (nested != null) return nested;
        }
        return null;
    }

    private Song? ItemUnder(Point point)
    {
        var element = lstSongs.InputHitTest(point) as DependencyObject;
        while (element != null && element is not ListBoxItem)
        {
            element = System.Windows.Media.VisualTreeHelper.GetParent(element);
        }
        return (element as ListBoxItem)?.DataContext as Song;
    }

    private void RenumberSongs()
    {
        RenumberView();
    }

    /// <summary>QA hook: leaves a drag ghost floating and the list already reordered, for a screenshot.</summary>
    internal void RunDragVisualTest(double pointerY)
    {
        if (_view.Count < 3) return;
        var dragged = _view[0];
        BeginDrag(dragged);
        _grabOffsetY = _rowHeight / 2;
        Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        if (_ghost != null)
        {
            MoveGhost(_listToDragLayer.Y + pointerY - _grabOffsetY);
        }
        _insertIndex = FindInsertIndex(new Point(0, pointerY), dragged);
        OpenGap(_insertIndex);

    }

    /// <summary>QA hook: performs a reorder and reports whether rows were animated.</summary>
    internal string RunDropAnimationTest(int from, int to)
    {
        if (_player.Songs.Count <= Math.Max(from, to)) return "not enough songs";
        var before = CaptureItemOffsets();
        var moved = _view[from];
        _view.Move(from, to);
        RenumberView();
        _player.MoveSong(from, to);
        AnimateReorder(before);
        Dispatcher.Invoke(() => { }, DispatcherPriority.Render);
        Dispatcher.Invoke(() => { }, DispatcherPriority.Background);

        int animated = 0;
        foreach (var song in _player.Songs)
        {
            if (lstSongs.ItemContainerGenerator.ContainerFromItem(song) is ListBoxItem item &&
                item.RenderTransform is TranslateTransform translate && Math.Abs(translate.Y) > 0.01)
                animated++;
        }
        return $"moved={moved.DisplayTitle} from={from} to={to} rowsTracked={before.Count} animating={animated}";
    }

    private async void OnPlayAllClick(object sender, RoutedEventArgs e)
    {
        if (_player.Songs.Count == 0) return;
        await _player.PlayAsync(_player.Songs[0]);
    }

    // ---------- view state ----------
    private void OnViewChanged()
    {
        Dispatcher.Invoke(() =>
        {
            txtViewName.Text = _player.ViewName;
            txtViewSub.Text = _player.ViewSubtitle;
            // Playlists / the local library carry a decoded bitmap; streamed queues carry a URL.
            var headerCover = _player.ViewCoverImage
                              ?? (_player.ViewCoverUrl != null ? TryImage(_player.ViewCoverUrl) : null);
            imgHeader.Source = headerCover;
            txtHeaderGlyph.Visibility = headerCover == null ? Visibility.Visible : Visibility.Collapsed;
            bool libraryActive = _player.ViewName is "本地音乐" or "音乐库";
            btnLocal.Background = libraryActive
                ? (System.Windows.Media.Brush)FindResource("NavActiveBrush")
                : Brushes.Transparent;
            btnOnline.Background = _player.IsOnlineView
                ? (System.Windows.Media.Brush)FindResource("NavActiveBrush")
                : Brushes.Transparent;
            // With a transparent background the active pill has no fill at all, so the accent ink is what
            // says "this is the current view".
            btnLocal.Foreground = libraryActive
                ? (System.Windows.Media.Brush)FindResource("AccentBrush")
                : (System.Windows.Media.Brush)FindResource("TextDimBrush");
            btnOnline.Foreground = _player.IsOnlineView
                ? (System.Windows.Media.Brush)FindResource("AccentBrush")
                : (System.Windows.Media.Brush)FindResource("TextDimBrush");
            // The same box filters the list locally and searches the server. No placeholder text: the
            // box keeps just its magnifier icon (user request, 2026-11-27).
            // Leaving the online view must drop its keyword from the shared box: the same text would
            // otherwise filter the library that is being opened next, and a keyword with no local
            // match empties the list. The text is remembered instead of thrown away, so coming back
            // to 在线搜索 re-runs the same search (user asked for that, 2026-11-26).
            if (_wasOnlineView && !_player.IsOnlineView)
            {
                _onlineSearchTimer?.Stop();
                _savedOnlineKeyword = txtSearch.Text?.Trim() ?? "";
                if (txtSearch.Text.Length > 0) txtSearch.Text = "";
            }
            _wasOnlineView = _player.IsOnlineView;
            _libraryActive = libraryActive;
            UpdateConfigNav();
            btnPlayAll.IsEnabled = _player.Songs.Count > 0;
            ApplyFilter();
            emptyState.Visibility = _player.Songs.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            lstSongs.Visibility = _player.Songs.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            UpdateEmptyStateText();
            UpdateListFooter();
        });
    }

    /// <summary>QA: how many rows the list is actually showing after filtering.</summary>
    public int DebugViewCount => _view.Count;

    /// <summary>QA: remove a row through the same path the hover button uses.</summary>
    public string DebugRemoveAt(int index)
    {
        if (index < 0 || index >= _view.Count) return $"index {index} out of range (count={_view.Count})";
        var song = _view[index];
        RemoveSong(song);
        return $"removed='{song.DisplayTitle}' scope='{_player.RemoveScopeText}' " +
               $"bar={undoBar.Visibility} text='{txtUndo.Text}' remaining={_player.Songs.Count}";
    }

    /// <summary>QA: press 撤销 the way the user would.</summary>
    public string DebugUndoRemove()
    {
        if (_pendingRemoval == null) return "nothing pending";
        var title = _pendingRemoval.Song.DisplayTitle;
        OnUndoClick(this, new RoutedEventArgs());
        return $"undone='{title}' rows={_player.Songs.Count} bar={undoBar.Visibility}";
    }

    /// <summary>QA: where the undo bar actually ended up after the show animation.</summary>
    public string DebugUndoState()
    {
        var point = undoBar.TranslatePoint(new Point(0, 0), this);
        return $"vis={undoBar.Visibility} opacity={undoBar.Opacity:0.00} " +
               $"at={point.X:0},{point.Y:0} size={undoBar.ActualWidth:0}x{undoBar.ActualHeight:0} " +
               $"text='{txtUndo.Text}'";
    }

    /// <summary>QA: positions/sizes of the player-bar pieces, relative to the window.</summary>
    public string DebugLayout()
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine($"window {ActualWidth:0.0}x{ActualHeight:0.0}");
        sb.AppendLine($"hotkeys registered={_hotkeys.RegisteredCount} failed={_hotkeys.Failed.Count} " +
                      $"codes=[{string.Join(",", _hotkeys.FailCodes.Select(kv => $"{kv.Key}={kv.Value}"))}] " +
                      $"binds=[{_settings.KeyAboveApps}|{_settings.KeyLyrics}|{_settings.KeyPlayPause}|{_settings.KeyNext}|{_settings.KeyPrevious}]");
        // 背景图的实际尺寸/负边距：磨砂变大小时 Width/Height 应该**不变**（只该多露出外围像素），
        // 以前是 UniformToFill 填满被负边距撑大的盒子，所以磨砂越大图越放大。
        var bmpSize = (themeImage.Source as BitmapSource);
        sb.AppendLine($"themeImage w={themeImage.Width:0.0} h={themeImage.Height:0.0} " +
                      $"margin={themeImage.Margin.Left:0.0} " +
                      $"src={(bmpSize == null ? "none" : $"{bmpSize.PixelWidth}x{bmpSize.PixelHeight}")} " +
                      $"blur={_settings.ThemeBlur:0} seeThrough={_seeThrough} geom='{_geomLog}'");
        if (FindName("playerBar") is Grid bar)
        {
            sb.AppendLine($"playerBar {bar.ActualWidth:0.0}x{bar.ActualHeight:0.0} cols=" +
                          string.Join(",", bar.ColumnDefinitions.Select(c => c.ActualWidth.ToString("0.0"))));
            foreach (FrameworkElement child in bar.Children)
            {
                var cp = child.TransformToAncestor(this).Transform(new Point(0, 0));
                sb.AppendLine($"  child {child.GetType().Name} col={Grid.GetColumn(child)} " +
                              $"x={cp.X:0.0} w={child.ActualWidth:0.0} ha={child.HorizontalAlignment}");
            }
        }
        foreach (var name in new[]
                 {
                     "centerBlock", "seekRow",
                     "imgCover", "txtTitle", "btnPrev", "btnPlay", "btnNext",
                     "txtPos", "sldProgress", "txtDur", "btnPlayMode", "chkLyrics", "sldVolume",
                 })
        {
            if (FindName(name) is not FrameworkElement fe)
            {
                sb.AppendLine($"{name}: missing");
                continue;
            }
            var p = fe.TransformToAncestor(this).Transform(new Point(0, 0));
            sb.AppendLine($"{name}: x={p.X:0.0} y={p.Y:0.0} w={fe.ActualWidth:0.0} h={fe.ActualHeight:0.0}");
        }
        return sb.ToString();
    }

    private static BitmapImage? TryImage(string url)
    {
        try
        {
            var image = new BitmapImage();
            image.BeginInit();
            image.UriSource = new Uri(url, UriKind.Absolute);
            image.DecodePixelWidth = 200;
            image.CacheOption = BitmapCacheOption.OnLoad;
            image.EndInit();
            return image;
        }
        catch { return null; }
    }

    private void ApplyFilter()
    {
        var query = txtSearch.Text?.Trim() ?? "";
        // Online results are already the answer to a server-side search; filtering them again by the
        // same keyword would hide every row whose title happens not to contain it.
        var matches = query.Length == 0 || _player.IsOnlineView
            ? _player.Songs.ToList()
            : _player.Songs.Where(s => s.DisplayTitle.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                                    || s.DisplayArtist.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                                    || s.Album.Contains(query, StringComparison.CurrentCultureIgnoreCase)).ToList();
        _view.Clear();
        foreach (var song in matches) _view.Add(song);
        RenumberView();
        UpdateListFooter();
    }

    private void RenumberView()
    {
        for (int i = 0; i < _view.Count; i++) _view[i].Index = i + 1;
    }

    /// <summary>Empty-state wording depends on where the empty list came from: a playlist whose
    /// files were moved away needs a different hint than an untouched library.</summary>
    private void UpdateEmptyStateText()
    {
        if (_player.IsOnlineView)
        {
            txtEmptyTitle.Text = "还没有搜索结果";
            txtEmptyHint.Text = "在上面的搜索框输入歌名、歌手或专辑，回车即可搜索网易云音乐";
            return;
        }
        var playlist = _player.PlaylistInView;
        if (playlist != null)
        {
            txtEmptyTitle.Text = "这个歌单里没有可播放的文件";
            txtEmptyHint.Text = playlist.MissingCount > 0
                ? $"其中 {playlist.MissingCount} 个条目指向的文件已不存在\n右键歌单 →「清理失效条目」，或「添加歌曲…」重新添加"
                : "右键歌单 →「添加歌曲…」，把音频文件加进来";
            return;
        }
        txtEmptyTitle.Text = "这里是空的";
        txtEmptyHint.Text = "点左侧「本地音乐」选择你的音乐目录";
    }

    /// <summary>Footer line: how many tracks and how long the current list is.</summary>
    private void UpdateListFooter()
    {
        int count = _view.Count;
        if (count == 0)
        {
            txtListFooter.Text = "";
            return;
        }
        double seconds = _view.Sum(s => s.Duration.TotalSeconds);
        int minutes = (int)Math.Round(seconds / 60);
        string length = minutes >= 60 ? $"{minutes / 60} 小时 {minutes % 60} 分钟" : $"{minutes} 分钟";
        txtListFooter.Text = $"共 {count} 首 · {length}";
    }

    private void OnSearchChanged(object sender, TextChangedEventArgs e)
    {
        if (_player.IsOnlineView)
        {
            _onlineSearchTimer?.Stop();
            _onlineSearchTimer?.Start();
            return;
        }
        ApplyFilter();
    }

    private async void OnSearchKeyDown(object sender, System.Windows.Input.KeyEventArgs e)
    {
        if (e.Key != System.Windows.Input.Key.Enter) return;
        e.Handled = true;
        _onlineSearchTimer?.Stop();
        _savedOnlineKeyword = txtSearch.Text?.Trim() ?? "";
        await _player.ShowOnlineSearchAsync(txtSearch.Text);
    }

    /// <summary>Opens the online search view; the search box then queries the server instead of
    /// filtering the local list. Clicking it while already there keeps the current results — it used
    /// to re-search with an empty keyword and blank the whole list.</summary>
    private async void OnOnlineClick(object sender, RoutedEventArgs e) => await EnterOnlineViewAsync();

    private async Task EnterOnlineViewAsync()
    {
        CloseConfigPage();
        if (_player.IsOnlineView)
        {
            txtSearch.Focus();
            txtSearch.SelectAll();
            return;
        }
        // Coming back from the library: restore the last keyword and run that search again.
        var keyword = _savedOnlineKeyword;
        if (keyword.Length > 0 && !string.Equals(txtSearch.Text, keyword, StringComparison.Ordinal))
            txtSearch.Text = keyword;
        await _player.ShowOnlineSearchAsync(keyword);
        _savedOnlineKeyword = keyword;
        txtSearch.Focus();
        txtSearch.SelectAll();
    }

    /// <summary>QA: the search box text, the keyword the online view holds, and the row count.</summary>
    internal string DebugOnlineState() =>
        $"box='{txtSearch.Text}' saved='{_savedOnlineKeyword}' keyword='{_player.LastOnlineKeyword}' " +
        $"online={_player.IsOnlineView} songs={_player.Songs.Count} rows={_view.Count} " +
        $"subtitle='{_player.ViewSubtitle}'";

    /// <summary>QA: click 在线搜索 the way the user would.</summary>
    internal void DebugEnterOnline() => _ = EnterOnlineViewAsync();

    /// <summary>QA: put text in the search box (what typing would leave behind).</summary>
    internal void DebugSetSearchText(string text) => txtSearch.Text = text ?? "";

    /// <summary>Pastable NetEase session cookie — the same one the web player uses. Without it the
    /// search still works anonymously, but lossless and VIP-only tracks stay unavailable.</summary>
    private async void OnNeteaseCookieClick(object sender, RoutedEventArgs e)
    {
        const string hint = "浏览器登录 music.163.com 后打开开发者工具 → 网络 → 任意请求的 Cookie，整段粘贴到这里（要含 MUSIC_U）。留空即匿名。";
        string? value;
        if (_settings.GlassUi)
        {
            value = await ShowPromptAsync("网易云 Cookie", _settings.NeteaseCookie ?? "", hint);
        }
        else
        {
            var prompt = new PromptWindow("网易云 Cookie", _settings.NeteaseCookie ?? "", hint) { Owner = this };
            if (prompt.ShowDialog() != true) return;
            value = prompt.Value;
        }
        if (value == null) return;
        _settings.NeteaseCookie = value;
        SettingsStore.Save(_settings);
        ApplyNeteaseSettings();
        _player.SetNotice(value.Length == 0 ? "已切换为匿名访问" : "已填入 Cookie，重新播放一次即可生效");
        if (_player.IsOnlineView) _ = _player.ShowOnlineSearchAsync(txtSearch.Text);
    }

    private void OnNeteaseClearClick(object sender, RoutedEventArgs e)
    {
        _settings.NeteaseCookie = "";
        SettingsStore.Save(_settings);
        ApplyNeteaseSettings();
        _player.SetNotice("已清除 Cookie，按匿名方式访问");
    }

    private void OnNeteaseQualityClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string quality }) return;
        _settings.NeteaseQuality = quality;
        SettingsStore.Save(_settings);
        ApplyNeteaseSettings();
        var label = NeteaseApi.QualityChoices.FirstOrDefault(q => q.Value == quality).Label ?? quality;
        _player.SetNotice("在线音质：" + label);
    }

    private void ApplyNeteaseSettings()
    {
        NeteaseApi.Cookie = _settings.NeteaseCookie ?? "";
        NeteaseApi.Quality = _settings.NeteaseQuality ?? "exhigh";
    }

    /// <summary>Rebuilds the 落雪 submenu each time it opens: imported scripts change at runtime.</summary>
    private void OnOnlineMenuOpening(object sender, ContextMenuEventArgs e)
    {
        try
        {
            LxStore.Load();
            miLxSmart.IsChecked = LxStore.SmartSwitch;
            // The first four items are fixed (导入 / 分隔线 / 自动切换 / 移除); everything after is a script.
            while (miLx.Items.Count > 4) miLx.Items.RemoveAt(miLx.Items.Count - 1);

            if (LxStore.Entries.Count == 0)
            {
                miLx.Items.Add(new MenuItem { Header = "（还没有导入脚本）", IsEnabled = false });
                return;
            }
            miLx.Items.Add(new Separator());
            foreach (var entry in LxStore.Entries)
            {
                var item = new MenuItem
                {
                    Header = entry.Error != null ? $"{entry.Name}（{entry.Error}）" : $"{entry.Name}  ·  {entry.Summary}",
                    IsCheckable = true,
                    IsChecked = entry.Id == LxStore.ActiveId,
                    Tag = entry.Id,
                    IsEnabled = entry.Error == null,
                };
                item.Click += OnLxPickClick;
                miLx.Items.Add(item);
            }
        }
        catch
        {
            // A broken index must never make the whole context menu unusable.
        }
    }

    private void OnLxPickClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem { Tag: string id }) return;
        LxStore.SetActive(id);
        var entry = LxStore.Entries.FirstOrDefault(x => x.Id == id);
        _player.SetNotice("落雪音源：" + (entry?.Name ?? id));
    }

    private void OnLxSmartClick(object sender, RoutedEventArgs e)
    {
        LxStore.SetSmartSwitch(miLxSmart.IsChecked);
        _player.SetNotice(LxStore.SmartSwitch ? "已开启：多个音源依次尝试" : "已关闭自动切换");
    }

    private void OnLxRemoveClick(object sender, RoutedEventArgs e)
    {
        if (LxStore.ActiveId.Length == 0)
        {
            _player.SetNotice("还没有选择中的落雪音源");
            return;
        }
        var name = LxStore.Entries.FirstOrDefault(x => x.Id == LxStore.ActiveId)?.Name ?? "音源";
        LxStore.Remove(LxStore.ActiveId);
        _player.SetNotice("已移除：" + name);
    }

    private void OnLxImportClick(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择落雪（LX）音源脚本",
            Multiselect = true,
            Filter = "落雪音源脚本 (*.js)|*.js|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        int ok = 0;
        var problems = new List<string>();
        foreach (var path in dialog.FileNames)
        {
            try
            {
                var entry = LxStore.Import(path);
                if (entry.Error != null) problems.Add($"{entry.Name}：{entry.Error}");
                else ok++;
            }
            catch (Exception ex)
            {
                problems.Add(System.IO.Path.GetFileName(path) + "：" + ex.Message);
            }
        }
        _player.SetNotice(problems.Count == 0
            ? $"已导入 {ok} 个音源"
            : $"导入 {ok} 个，{problems.Count} 个有问题：{problems[0]}");
    }

    // ---------- account ----------
    private async void OnLocalClick(object sender, RoutedEventArgs e)
    {
        CloseConfigPage();
        await _player.ShowLibraryAsync();
    }

    /// <summary>Picks audio files (sound files only) and adds them to the library list.</summary>
    private async void OnAddFilesClick(object sender, RoutedEventArgs e)
    {
        CloseConfigPage();
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择音频文件",
            Multiselect = true,
            Filter = AudioFilter,
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(this) != true) return;
        await _player.AddLibraryFilesAsync(dialog.FileNames);
    }

    private async void OnPickFolderClick(object sender, RoutedEventArgs e)
    {
        CloseConfigPage();
        var folder = FolderPicker.Pick("选择音乐文件夹（同名 .lrc 会自动识别）", _settings.MusicFolder);
        if (string.IsNullOrEmpty(folder)) return;
        _settings.LibraryFiles.Clear();
        SettingsStore.Save(_settings);
        await _player.ShowLocalAsync(folder);
    }

    private async void OnClearLibraryClick(object sender, RoutedEventArgs e)
    {
        _settings.LibraryFiles.Clear();
        SettingsStore.Save(_settings);
        await _player.ShowLibraryAsync();
    }

    /// <summary>One click on a row plays it. Clicks on the row's own buttons (remove, etc.) are left
    /// alone, and a click that turned into a drag never reaches here because the drag loop swallows
    /// the release.</summary>
    private async void OnSongClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindAncestor<Button>(source) != null) return;
        var hit = ItemUnder(e.GetPosition(lstSongs));
        if (hit == null) return;
        if (_player.Current == hit)
        {
            _player.Toggle();
            return;
        }
        await _player.PlayAsync(hit);
    }

    private static T? FindAncestor<T>(DependencyObject node) where T : DependencyObject
    {
        while (node != null)
        {
            if (node is T match) return match;
            node = node is System.Windows.Media.Visual || node is System.Windows.Media.Media3D.Visual3D
                ? System.Windows.Media.VisualTreeHelper.GetParent(node)
                : System.Windows.LogicalTreeHelper.GetParent(node);
        }
        return null;
    }

    // ---------- transport ----------
    private async void OnPlayClick(object sender, RoutedEventArgs e)
    {
        if (_player.Current == null)
        {
            if (lstSongs.SelectedItem is Song selected) await _player.PlayAsync(selected);
            else _player.ToggleOrStart();
            return;
        }
        _player.Toggle();
    }

    private void OnPrevClick(object sender, RoutedEventArgs e) => _player.Previous();
    private void OnNextClick(object sender, RoutedEventArgs e) => _player.Next();

    private bool _seeking;
    private bool _syncingProgress;
    private string _lastPosLabel = "";
    private string _lastDurLabel = "";

    /// <summary>正在把「上次听到哪」回填到进度条：这段时间里的 Value 变化不是用户操作，不能触发 seek。</summary>
    private bool _restoringResume;

    /// <summary>拖动进度条：过程中不 seek（媒体管线会被打崩），松手才跳一次。</summary>
    private void EndSeek()
    {
        if (!_seeking) return;
        _seeking = false;
        _lastSeekUtc = DateTime.UtcNow;
        _player.Seek(sldProgress.Value * 1000);
    }

    private DateTime _lastSeekUtc = DateTime.MinValue;

    /// <summary>松手时已经 seek 过一次，Value 还会再报一次变化，这里要挡掉，否则一次点击跳两下。</summary>
    private void OnProgressChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_restoringResume || _syncingProgress) return;
        if (_seeking || sldProgress.IsMouseCaptureWithin) return;
        if ((DateTime.UtcNow - _lastSeekUtc).TotalMilliseconds < 600) return;
        if (Math.Abs(_player.RawPositionMs / 1000.0 - e.NewValue) > 1.2)
            _player.Seek(e.NewValue * 1000);
    }

    private bool _volumeDragging;

    private void OnVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded) return;
        _player.Playback.SetVolume(e.NewValue);
        _settings.Volume = e.NewValue;
        // 拖动时每改一格都写一次 settings.json 会卡，松手时统一落一次。
        if (!_volumeDragging) SettingsStore.Save(_settings);
    }

    private void EndVolume()
    {
        if (!_volumeDragging) return;
        _volumeDragging = false;
        SettingsStore.Save(_settings);
    }

    // ---------- state ----------
    private void OnStateChanged()
    {
        Dispatcher.Invoke(() =>
        {
            bool playing = _player.PlaybackState;
            pathPlayIcon.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
            pathPauseIcon.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
            if (_player.Notice is { } notice) txtViewSub.Text = notice;
            else if (_player.Playback.Failure is { } failure) txtViewSub.Text = failure;
            else if (_player.Preparing is { } preparing) txtViewSub.Text = preparing;
            else if (_player.IsTrial) txtViewSub.Text = "试听片段 · 网易云 VIP 歌曲登录后可完整播放";
        });
    }

    private void OnTrackChanged()
    {
        Dispatcher.Invoke(() =>
        {
            var song = _player.Current;
            txtTitle.Text = song?.DisplayTitle ?? "未在播放";
            // Artist only: the player bar used to append " · 本地" / " · 网易云", which the user asked to
            // drop (1.2.68) — the row is about the song, not where it came from.
            txtArtist.Text = song?.DisplayArtist ?? "";
            imgCover.Source = song?.Cover;
            RefreshCoverBackdrop();
            sldProgress.Maximum = Math.Max(1, song?.Duration.TotalSeconds ?? 0);
            sldProgress.Value = 0;
            txtDur.Text = song?.DurationText ?? "0:00";

            if (song != null && _settings.Enabled)
            {
                EnsureDesktopLyrics();
                UpdateOverlayForFocus();
            }
        });
    }

    /// <summary>Online artwork arrives after the track started. Repainting only on TrackChanged meant
    /// the player bar stayed on the glyph and the "follow the cover" backdrop fell back to a solid
    /// colour until the next song.</summary>
    private void OnCoverArrived(Song song)
    {
        Dispatcher.Invoke(() =>
        {
            if (!ReferenceEquals(_player.Current, song)) return;
            imgCover.Source = song.Cover;
            RefreshCoverBackdrop();
        });
    }

    private void OnTick(double positionMs)
    {
        var total = _player.Playback.DurationMs;
        if (total <= 0) return;
        // While the user holds the thumb, playback must not drag the value back under the cursor.
        if (_seeking) return;
        // 文件的时长标签可能不存在（网易云下载的 mp3 就没有），OnTrackChanged 里 Maximum 会退化成
        // 1 秒，于是刚开始播放滑块就顶到最右。以媒体自己报的时长为准，差超过 1.5 秒就纠正回来。
        double realTotal = total / 1000.0;
        if (Math.Abs(sldProgress.Maximum - realTotal) > 1.5)
        {
            sldProgress.Maximum = realTotal;
            if (_player.Current is { } song &&
                Math.Abs((song.Duration - TimeSpan.FromMilliseconds(total)).TotalSeconds) > 1.5)
                song.Duration = TimeSpan.FromMilliseconds(total);
        }
        // The slider is advanced by the compositor tick (UpdateMainProgress) so its animation follows
        // the same 180Hz clock as the player page. Here only the range and (rarely changing) labels
        // are maintained; assigning the same label text at 60Hz was unnecessary text/layout churn.
        string pos = FormatTime(positionMs / 1000);
        if (!string.Equals(pos, _lastPosLabel, StringComparison.Ordinal))
        {
            _lastPosLabel = pos;
            txtPos.Text = pos;
        }
        string dur = FormatTime(total / 1000);
        if (!string.Equals(dur, _lastDurLabel, StringComparison.Ordinal))
        {
            _lastDurLabel = dur;
            txtDur.Text = dur;
        }
    }

    /// <summary>Called from the composition tick: keep the main player-bar seek slider moving at the
    /// actual frame rate (the background timer alone capped its motion at the UI clock rate).</summary>
    private void UpdateMainProgress()
    {
        if (_seeking || _restoringResume || !playerBar.IsVisible) return;
        double total = _player.Playback.DurationMs;
        if (total <= 0) return;
        _syncingProgress = true;
        try
        {
            sldProgress.Value = Math.Clamp(_player.PositionMs / 1000, 0, total / 1000);
        }
        finally
        {
            _syncingProgress = false;
        }
    }

    private static string FormatTime(double seconds)
    {
        if (seconds < 0 || double.IsNaN(seconds)) seconds = 0;
        int s = (int)seconds;
        return $"{s / 60}:{s % 60:00}";
    }

    /// <summary>QA: what the player bar's seek row is showing right now.</summary>
    internal string DebugProgressBar() =>
        $"value={sldProgress.Value:0.00} max={sldProgress.Maximum:0.00} pos={_player.RawPositionMs:0} " +
        $"dur={_player.Playback.DurationMs:0} playing={_player.PlaybackState} " +
        $"posText={txtPos.Text} durText={txtDur.Text} cur='{_player.Current?.DisplayTitle}'";

    // ---------- desktop lyrics ----------
    private void EnsureDesktopLyrics()
    {
        if (_desktop != null) return;
        _desktop = new DesktopLyricsWindow(_player, _settings);
        _desktop.SettingsRequested += OpenSettings;
    }

    private void ShowDesktopLyrics()
    {
        EnsureDesktopLyrics();
        _settings.Enabled = true;
        _desktop!.ApplySettings(_settings);
        if (!_desktop.IsVisible) _desktop.Show();
    }

    private void OnLyricsToggle(object sender, RoutedEventArgs e)
    {
        if (!IsLoaded || _suppressToggle) return;
        SetLyricsEnabled(chkLyrics.IsChecked == true, save: true);
    }

    // ---------- now playing page (inside this window) ----------
    private NowPlayingView? _nowPlayingView;
    private bool _pageClosing;

    /// <summary>Click on the empty part of the player bar opens the now-playing page; clicks that land
    /// on a button / slider / switch keep their own meaning.</summary>
    private void OnPlayerBarClick(object sender, MouseButtonEventArgs e)
    {
        for (var node = e.OriginalSource as DependencyObject; node != null; node = VisualTreeHelper.GetParent(node))
        {
            if (node is ButtonBase or Slider or Thumb) return;
        }
        OpenNowPlaying();
    }

    private void BarLog(string text)
    {
        try
        {
            System.IO.File.AppendAllText(System.IO.Path.Combine(AppPaths.DataDir, "click.log"),
                $"{DateTime.Now:HH:mm:ss} {text}\n");
        }
        catch { }
    }

    // ---------- 清除界面（只留背景色 / 背景图 / 频谱 / 字幕） ----------
    /// <summary>侧栏、列表、播放条，以及播放页的封面与控键全部收起来，剩下的就是背景装饰和字幕。
    /// 默认关闭，而且不跨启动记忆 —— 否则下次打开会是一片"空白"窗口，用户找不到恢复入口。</summary>
    private bool _cleanUi;
    /// <summary>玻璃模式（背景色=全透明）下自绘的最小化 / 关闭按钮，清理界面时一起收起来。</summary>
    private StackPanel? _glassButtons;

    internal bool CleanUiActive => _cleanUi;

    private void ToggleCleanUi()
    {
        if (_cleanUi)
        {
            SetCleanUi(false);
            ShowHotkeyToast("界面已恢复");
        }
        else
        {
            SetCleanUi(true);
            string hint = _settings.KeyCleanUi is { Length: > 0 } key ? $"，再按 {key} 或 Esc 恢复" : "，按 Esc 恢复";
            ShowHotkeyToast("已清除界面" + hint);
        }
    }

    private void SetCleanUi(bool on)
    {
        _cleanUi = on;
        ApplyCleanUiVisibility();
        // 播放页：只留背景层 + 字幕。
        _nowPlayingView?.SetChromeVisible(!on);
    }

    /// <summary>按当前状态把"该显示什么"重新摆一遍。转场结束、窗口尺寸重建后都要再叫一次。</summary>
    private void ApplyCleanUiVisibility()
    {
        if (_cleanUi)
        {
            sidebarLayer.Visibility = Visibility.Collapsed;
            libraryLayer.Visibility = Visibility.Collapsed;
        }
        else
        {
            // 播放页开着时，下面这两层本来就该是收起的（转场结束时会收起它们）。
            bool page = playerPage.Visibility == Visibility.Visible;
            sidebarLayer.Visibility = page ? Visibility.Collapsed : Visibility.Visible;
            libraryLayer.Visibility = page ? Visibility.Collapsed : Visibility.Visible;
        }
        if (_glassButtons != null)
            _glassButtons.Visibility = _cleanUi ? Visibility.Collapsed : Visibility.Visible;
    }

    /// <summary>Shows the now-playing page on top of the library inside the same window. The page's
    /// layouts need a much smaller window than the library does, so the window minimum is relaxed
    /// while it is open (that is how you reach the portrait form by dragging).</summary>
    private void OpenNowPlaying()
    {
        // 设置页 → 播放页：活动中的设置页不先硬关，留给下面 libraryLayer 的整层淡出带下去，
        // 读起来和「主页 → 播放页」同一套转场；逻辑状态在这里先收好，转场结束后再清控件。
        if (playerPage.Visibility == Visibility.Visible && !_pageClosing)
            CloseConfigPageImmediate();
        else if (_configPage != null && configHost.Visibility == Visibility.Visible)
            DetachConfigPageForPlayer();
        else
            CloseConfigPageImmediate();
        try
        {
            if (_nowPlayingView == null)
            {
                _nowPlayingView = new NowPlayingView(_player, _settings);
                _nowPlayingView.BackRequested += CloseNowPlaying;
                _nowPlayingView.DesktopLyricsToggled += ReloadDesktopLyricsState;
                _nowPlayingView.BackdropBaked += OnPlayerBackdropBaked;
                // 页面上的开关也会改全局设置（比如「字幕透视翻转」）：走一遍 ApplySettings，
                // 桌面歌词才会跟着换透视并播过场。以前这条路径断了，只有从设置窗口拨才同步。
                _nowPlayingView.SettingsChanged += () => ApplySettings(_settings);
                playerPage.Children.Add(_nowPlayingView);
            }
            if (playerPage.Visibility == Visibility.Visible && !_pageClosing)
            {
                // 已经在播放页（连点两下播放条）：只刷新一下设置，不要把转场重放一遍。
                _nowPlayingView.RefreshFromSettings();
                return;
            }
            _pageClosing = false;
            MinWidth = 380;
            MinHeight = 460;
            // 曲库这层先留着：它要在 200ms 里淡出，壁纸层不动（那就是两页之间那段连续背景）。
            // 清除界面状态下它本来就该是收起的，这里不要把它拉出来。
            sidebarLayer.Visibility = _cleanUi ? Visibility.Collapsed : Visibility.Visible;
            libraryLayer.Visibility = _cleanUi ? Visibility.Collapsed : Visibility.Visible;
            themeBackdrop.Visibility = Visibility.Visible;
            surfaceLayer.Visibility = Visibility.Visible;
            playerPage.Visibility = Visibility.Visible;
            // 先摆成"全透明"，再跑布局、烘背景：这样即使中间有一帧被画出来，也不会先闪一下黑。
            _nowPlayingView.PrepTransition(0, 0, 14);
            // 先把布局跑出来再烘背景，否则第一帧的取景还是按封面比例算的。
            _nowPlayingView.EnsureBackdropReady();
            // 清除界面状态下，播放页只显示背景和字幕。
            _nowPlayingView.SetChromeVisible(!_cleanUi);
            AnimatePageIn();
            _nowPlayingView.RefreshFromSettings();
        }
        catch (Exception ex)
        {
            BarLog($"now playing failed {ex.GetType().Name}: {ex.Message}");
        }
    }

    /// <summary>转场代号：开/关/QA 直跳各加一，旧动画的回调看到代号变了就自己作废，
    /// 免得"开了又马上关"时旧回调把新状态又改回去。</summary>
    private int _pageAnimGen;

    /// <summary>转场是否正在跑。跑到一半时不许收起下面那层主题壁纸 —— 播放页底板要从透明
    /// 淡到不透明，壁纸一收就只剩黑。</summary>
    private bool _pageAnimating;

    /// <summary>打开转场，读起来是三拍：主界面 UI 退场 → 背景原地换过来 → 播放页的 UI 和字幕浮出来。
    /// 背景层全程不位移、不重新取景，所以不会再有"背景弹一下"。</summary>
    private void AnimatePageIn()
    {
        int gen = ++_pageAnimGen;
        _pageAnimating = true;
        var view = _nowPlayingView!;
        // 起点：页面在，但背景和 UI 都是透明的 —— 这时屏幕上其实还是曲库壁纸。
        view.PrepTransition(0, 0, 14);

        // 1) 主界面 UI 淡出（200ms）。壁纸留着，因为它和播放页壁纸是同一张图、同一取景。
        //    缓动必须用 EaseOut：淡出如果用 EaseIn，前 1/3 时间几乎不掉透明度，最后几十毫秒
        //    才一口气掉完 —— 看上去就是"卡一下然后瞬间消失"。
        FadeLibraryUi(0, 200, EasingMode.EaseOut, () =>
        {
            if (gen != _pageAnimGen) return;
            sidebarLayer.Visibility = Visibility.Collapsed;
            libraryLayer.Visibility = Visibility.Collapsed;
            // 设置页的控件跟着这一层淡完了，收起并恢复主页的可见状态，回来时不会又冒出设置页。
            FinishDeferredConfigPage();
            sidebarLayer.BeginAnimation(UIElement.OpacityProperty, null);
            libraryLayer.BeginAnimation(UIElement.OpacityProperty, null);
            sidebarLayer.Opacity = 1;
            libraryLayer.Opacity = 1;
        });

        // 2) 背景 200ms 原地淡入；UI + 字幕 120ms 后跟上，180ms 淡入并归位。
        view.FadeTransition(1, 1, 0, 200, 180, 120, () =>
        {
            if (gen != _pageAnimGen) return;
            _pageAnimating = false;
            // 页面壁纸已经铺满窗口，下面那层主题壁纸（整窗高斯模糊）留着只是白烧 GPU。
            // 封面还没到、页面背景还是空的时候先别收，等 OnPlayerBackdropBaked 收。
            if (view.BackdropReady) themeBackdrop.Visibility = Visibility.Collapsed;
            // 播放页的底板不透明，已经盖住主页的背景色层；整层收起，别在下面白画一层整窗 alpha。
            surfaceLayer.Visibility = Visibility.Collapsed;
            // 不透明的播放页已经盖住了主页频谱；停掉它的每帧重绘（播放页自己的频谱是另一份）。
            ApplySpectrumOcclusion();
            view.EndTransition();
        });
    }

    /// <summary>播放页背景烘好了：这时它才真正盖得住窗口，可以收起下面那层主题壁纸。</summary>
    private void OnPlayerBackdropBaked()
    {
        if (playerPage.Visibility == Visibility.Visible && !_pageClosing && !_pageAnimating)
        {
            themeBackdrop.Visibility = Visibility.Collapsed;
            surfaceLayer.Visibility = Visibility.Collapsed;
        }
    }

    /// <summary>关闭转场：反过来 —— 播放页 UI 先退，然后曲库 UI 淡回来、播放页背景淡出去。</summary>
    private void CloseNowPlaying()
    {
        if (playerPage.Visibility != Visibility.Visible || _pageClosing) return;
        _pageClosing = true;
        // 关闭转场一开始就让主页频谱重新画起来：页面背景淡出的那段时间它要露出来。
        ApplySpectrumOcclusion();
        // 如果入场淡出还没把设置页的控件清掉，现在先清好，下面要让主页重新淡进来。
        FinishDeferredConfigPage();
        int gen = ++_pageAnimGen;

        // 尺寸先恢复：必须在播放页还盖满窗口时做，否则用户会看到列表页被"挤"一下。
        if (ActualWidth < 1080) Width = 1180;
        if (ActualHeight < 600) Height = 760;
        MinWidth = 1080;
        MinHeight = 600;
        // 窗口尺寸变了，背景要按新形状重烘，趁页面还盖着先烘好（否则会在淡出途中换一次取景）。
        _nowPlayingView?.EnsureBackdropReady();

        var view = _nowPlayingView;
        if (view == null)
        {
            FinishClose();
            return;
        }

        // 1) 播放页 UI 先退（150ms），背景留在原地。
        view.FadeTransition(1, 0, 10, 150, 150, 0, () =>
        {
            if (gen != _pageAnimGen) return;
            // 2) 曲库 UI 从透明淡回来，同时播放页背景淡出去 —— 两张背景同一取景，中间不跳。
            if (!_cleanUi)
            {
                sidebarLayer.Visibility = Visibility.Visible;
                libraryLayer.Visibility = Visibility.Visible;
                sidebarLayer.Opacity = 0;
                libraryLayer.Opacity = 0;
                FadeLibraryUi(1, 180, EasingMode.EaseOut, null);
            }
            themeBackdrop.Visibility = Visibility.Visible;
            surfaceLayer.Visibility = Visibility.Visible;
            view.FadeTransition(0, 0, 10, 180, 180, 0, () =>
            {
                if (gen != _pageAnimGen) return;
                FinishClose();
            });
        });
    }

    private void FinishClose()
    {
        _pageAnimating = false;
        FinishDeferredConfigPage();
        sidebarLayer.BeginAnimation(UIElement.OpacityProperty, null);
        libraryLayer.BeginAnimation(UIElement.OpacityProperty, null);
        sidebarLayer.Opacity = 1;
        libraryLayer.Opacity = 1;
        themeBackdrop.Visibility = Visibility.Visible;
        surfaceLayer.Visibility = Visibility.Visible;
        _nowPlayingView?.EndTransition();
        playerPage.Visibility = Visibility.Collapsed;
        _pageClosing = false;
        // 清除界面状态下，曲库那两层要保持收起（上面那几行是给正常状态用的）。
        ApplyCleanUiVisibility();
        ApplySpectrumOcclusion();
        ScheduleGhostBackdropPrewarm();
    }

    /// <summary>主页 UI（侧栏 + 列表）成组淡入淡出：两条动画都结束了才回调。</summary>
    private void FadeLibraryUi(double to, int ms, EasingMode mode, Action? completed)
    {
        var dur = new Duration(TimeSpan.FromMilliseconds(Math.Max(1, ms)));
        var ease = new QuadraticEase { EasingMode = mode };
        int pending = 2;
        Action step = () =>
        {
            if (--pending > 0) return;
            completed?.Invoke();
        };
        foreach (var layer in new FrameworkElement[] { sidebarLayer, libraryLayer })
        {
            var anim = new DoubleAnimation(to, dur) { EasingFunction = ease };
            anim.Completed += (_, _) => step();
            layer.BeginAnimation(UIElement.OpacityProperty, anim);
        }
    }

    /// <summary>QA: open/close the in-window page without simulating input. 转场直接跳到终点，
    /// 截图不会抓到半透明的一帧。</summary>
    /// <summary>QA: start the home → settings transition and let the caller sample mid-flight.</summary>
    internal void DebugOpenConfigPageAnimated() =>
        OpenConfigPage(ConfigPageKind.Appearance, ConfigOpenEffect.FromHome);

    /// <summary>QA: start a settings → settings transition (Appearance → Spectrum) without snapping.</summary>
    internal void DebugSwitchConfigPageAnimated() => TryOpenConfigPage(ConfigPageKind.Spectrum);

    /// <summary>QA: start the settings → home transition and let the caller sample mid-flight.</summary>
    internal void DebugCloseConfigPageAnimated() => CloseConfigPage();

    /// <summary>QA: start the settings → player transition without snapping to its end.</summary>
    internal void DebugOpenPlayerPageAnimated() => OpenNowPlaying();

    /// <summary>QA: transition state snapshot so mid-flight opacity / visibility can be asserted.</summary>
    internal string DebugConfigTransitionState() =>
        $"configHost.vis={configHost.Visibility} op={configHost.Opacity:0.00} y={EnsureLift(configHost).Y:0.0} kids={configHost.Children.Count} " +
        $"page={_configPage} deferred={_configDeferredForPlayer} gen={_configAnimGen} " +
        $"homeHeader={libraryHeader.Visibility}/{libraryHeader.Opacity:0.00} " +
        $"homeContent={libraryContent.Visibility}/{libraryContent.Opacity:0.00} " +
        $"sidebar={sidebarLayer.Visibility}/{sidebarLayer.Opacity:0.00} " +
        $"library={libraryLayer.Visibility}/{libraryLayer.Opacity:0.00} " +
        $"player={playerPage.Visibility} animating={_pageAnimating} closing={_pageClosing} pageGen={_pageAnimGen}";

    /// <summary>QA: open the background colour picker on the already-open appearance page.</summary>
    internal bool DebugShowSurfacePicker()
    {
        if (_configView is AppearanceSettingsView appearance)
        {
            appearance.DebugShowSurfacePicker();
            return true;
        }
        return false;
    }

    public void DebugOpenPlayerPage()
    {
        OpenNowPlaying();
        SettlePageTransition();
    }

    public void DebugClosePlayerPage()
    {
        CloseNowPlaying();
        SettlePageTransition();
    }

    /// <summary>把转场推到终点：按当前页面可见性决定落到哪一边，并作废还在跑的动画回调。</summary>
    private void SettlePageTransition()
    {
        _pageAnimGen++;
        _pageAnimating = false;
        bool pageUp = playerPage.Visibility == Visibility.Visible && !_pageClosing;
        if (_nowPlayingView != null)
        {
            if (pageUp)
            {
                // 还在入场途中就落地：直接按"播放页完全显示"收尾。
                _nowPlayingView.PrepTransition(1, 1, 0);
            }
            _nowPlayingView.EndTransition();
        }
        if (pageUp)
        {
            sidebarLayer.Visibility = Visibility.Collapsed;
            libraryLayer.Visibility = Visibility.Collapsed;
            themeBackdrop.Visibility = Visibility.Collapsed;
            surfaceLayer.Visibility = Visibility.Collapsed;
            FinishDeferredConfigPage();
        }
        else
        {
            FinishClose();
        }
        ApplySpectrumOcclusion();
    }

    public NowPlayingView? PlayerView => _nowPlayingView;
    public string DebugPlayerPageState() =>
        $"visible={playerPage.Visibility} view={(_nowPlayingView != null)} children={playerPage.Children.Count} " +
        $"mirrorLayout={_settings.PlayerMirrorLayout} lyricMirror={_settings.LyricMirror} " +
        $"stack={( _nowPlayingView != null ? _nowPlayingView.DebugLyricPlane() : "no-view")}";

    /// <summary>QA：手动触发一次翻转动画（截图要抓中间帧）。</summary>
    internal string DebugPlayFlipSpin() => _nowPlayingView?.PlayFlipSpin() ?? "no-page";

    /// <summary>QA：把过场冻结在一个固定时间点（ms）。</summary>
    internal void DebugSetFlipAngle(double timeMs) => _nowPlayingView?.DebugSetFlipAngle(timeMs);

    /// <summary>QA：走一遍「字幕透视翻转」开关的真实流程。</summary>
    internal string DebugToggleMirror() => _nowPlayingView?.DebugToggleMirror() ?? "no-page";

    /// <summary>QA：桌面歌词窗口（验真实路径上的翻转过场）。</summary>
    internal DesktopLyricsWindow? DebugDesktop => _desktop;

    /// <summary>QA：翻转的当前角度与快照状态。</summary>
    internal string DebugFlipAngle => _nowPlayingView?.DebugFlipAngle ?? "no-page";

    /// <summary>QA：一键进出「清除界面」，并报出各层当前状态。</summary>
    internal void DebugToggleCleanUi() => SetCleanUi(!_cleanUi);

    internal string DebugCleanUiState() =>
        $"clean={_cleanUi} sidebar={sidebarLayer.Visibility} library={libraryLayer.Visibility} " +
        $"page={playerPage.Visibility} backdrop={themeBackdrop.Visibility} " +
        $"spectrum={bottomSpectrum?.Visibility} glassButtons={_glassButtons?.Visibility.ToString() ?? "none"}";

    /// <summary>
    /// 频谱固定在「背景色之上、UI 之下」：主题封面(0) → 背景色 surfaceLayer(1) → 频谱(2)
    /// → 侧栏/曲库/设置页(3) → 播放页(10)。因此它不会被背景色盖住，也不会挡住按钮和文字。
    /// 播放页自带的那一份由播放页自己控制；这里在 playerPage 之下，不会和它重复。
    /// </summary>
    private void ApplySpectrumLayer()
    {
        if (bottomSpectrum == null) return;
        if (bottomSpectrum.Parent is Panel old) old.Children.Remove(bottomSpectrum);
        bottomSpectrum.VerticalAlignment = VerticalAlignment.Bottom;
        bottomSpectrum.HorizontalAlignment = HorizontalAlignment.Stretch;
        Panel.SetZIndex(bottomSpectrum, 2);
        rootGrid.Children.Add(bottomSpectrum);
        ApplySpectrumOcclusion();
    }

    /// <summary>
    /// 播放页的底板是不透明的，主页那条频谱放在它下面时根本看不见；但 SpectrumView 的
    /// CompositionTarget.Rendering 循环仍会每帧画 65 根柱子。播放页完全盖住后先 Suppress，
    /// 关闭转场开始时立刻恢复（那 200ms 里它要随着页面背景淡出露出来）。
    /// </summary>
    private void ApplySpectrumOcclusion()
    {
        if (bottomSpectrum == null) return;
        bottomSpectrum.Suppressed =
            playerPage.Visibility == Visibility.Visible && !_pageClosing && !_pageAnimating;
    }

    /// <summary>QA：背景暗度，走和界面外观滑块同一条路（ApplySettings）。</summary>
    internal string DebugSetScrim(double value)
    {
        _settings.ThemeScrim = Math.Clamp(value, 0, 100);
        ApplySettings(_settings);
        return $"scrim={_settings.ThemeScrim:0} opacity={themeScrim?.Opacity:0.00}";
    }

    /// <summary>QA：像按「清除」那样清掉一个快捷键，走真正的保存路径。</summary>
    internal void DebugClearHotkey(HotkeyAction action)
    {
        switch (action)
        {
            case HotkeyAction.AboveApps: _settings.KeyAboveApps = ""; break;
            case HotkeyAction.ToggleLyrics: _settings.KeyLyrics = ""; break;
            case HotkeyAction.PlayPause: _settings.KeyPlayPause = ""; break;
            case HotkeyAction.Next: _settings.KeyNext = ""; break;
            case HotkeyAction.Previous: _settings.KeyPrevious = ""; break;
            case HotkeyAction.TransparentBg: _settings.KeyTransparentBg = ""; break;
            case HotkeyAction.CleanUi: _settings.KeyCleanUi = ""; break;
        }
        var normalized = _settings.Normalized();
        _settings.CopyFrom(normalized);
        SettingsStore.Save(_settings);
        ApplyHotkeys();
    }

    /// <summary>QA：上一轮 ApplyHotkeys 里注册失败的动作数。</summary>
    internal string DebugHotkeyFailures => string.Join(",", _hotkeys.Failed);

    /// <summary>QA：背景暗度这条链路的实际状态（opacity / 已应用值 / 背景图尺寸）。</summary>
    internal string DebugScrimState =>
        $"opacity={themeScrim?.Opacity:0.000} applied={_themeScrimApplied:0.000} " +
        $"opacityLayer={themeBackdrop.Opacity:0.000} src={(themeImage.Source as BitmapSource)?.PixelWidth ?? 0} " +
        $"setting={_settings.ThemeScrim:0} surface={_settings.ThemeSurface} image='{_settings.ThemeImage}'";

    /// <summary>QA：让外部构造的窗口也能走主窗口的设置回调。</summary>
    internal void DebugApplySettings(AppSettings settings) => ApplySettings(settings);

    /// <summary>QA：把当前频谱挂载位置报出来（overlay / backdrop / 无父级）。</summary>
    internal string DebugSpectrumLayer()
    {
        var parent = bottomSpectrum?.Parent as FrameworkElement;
        var name = parent == null ? "none" : (ReferenceEquals(parent, themeBackdrop) ? "backdrop" : parent.Name);
        return $"{name} z={Panel.GetZIndex(bottomSpectrum)} pageZ={Panel.GetZIndex(playerPage)} " +
               $"vis={bottomSpectrum?.Visibility} op={bottomSpectrum?.Opacity:0.00}";
    }

    /// <summary>QA: switch the themed window backdrop on or off, so the resize cost of the full-window
    /// blur can be measured on its own.</summary>
    internal void DebugSetThemeBackdrop(bool on) =>
        themeBackdrop.Visibility = on ? Visibility.Visible : Visibility.Collapsed;

    private const int WM_ENTERSIZEMOVE = 0x0231;
    private const int WM_EXITSIZEMOVE = 0x0232;

    /// <summary>Tells the now-playing page to stop repainting while the window is being dragged, and
    /// to catch up once in a single paint when the loop ends.</summary>
    private IntPtr WindowLoopHook(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WM_ENTERSIZEMOVE) _nowPlayingView?.SetWindowDragHold(true);
        else if (msg == WM_EXITSIZEMOVE) _nowPlayingView?.SetWindowDragHold(false);
        return IntPtr.Zero;
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (modalLayer.Visibility == Visibility.Visible || pickerLayer.Visibility == Visibility.Visible)
        {
            base.OnKeyDown(e);
            return;
        }
        // 清除界面时 Esc 先用来恢复界面（否则一片空白窗口没法退出来）。
        if (e.Key == Key.Escape && _cleanUi)
        {
            SetCleanUi(false);
            ShowHotkeyToast("界面已恢复");
            e.Handled = true;
            base.OnKeyDown(e);
            return;
        }
        if (e.Key == Key.Escape && playerPage.Visibility == Visibility.Visible)
        {
            CloseNowPlaying();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && configHost.Visibility == Visibility.Visible)
        {
            // While recording a hotkey the Hotkey page handles Escape in its own PreviewKeyDown and
            // marks it handled; this branch is for the normal page-level close.
            CloseConfigPage();
            e.Handled = true;
        }
        base.OnKeyDown(e);
    }

    /// <summary>Called by the now-playing page when it toggles 桌面歌词 from there.</summary>
    public void ReloadDesktopLyricsState()
    {
        SetLyricsCheckbox(_settings.Enabled);
        if (_settings.Enabled) ShowDesktopLyrics();
        else _desktop?.Hide();
        UpdateOverlayForFocus();
    }

    private void OnPlayerBarDoubleClick(object sender, MouseButtonEventArgs e) => OpenNowPlaying();

    /// <summary>
    /// In-app glass replacement for PromptWindow, used only when GlassUi is on. Returns the trimmed
    /// text on 确定, or null on 取消/Escape.
    /// </summary>
    private async Task<string?> ShowPromptAsync(string title, string initial, string hint = "")
    {
        modalTitle.Text = title;
        modalHint.Text = hint ?? "";
        modalHint.Visibility = string.IsNullOrEmpty(hint) ? Visibility.Collapsed : Visibility.Visible;
        modalInput.Text = initial ?? "";
        sidebarLayer.IsEnabled = false;
        libraryLayer.IsEnabled = false;
        playerPage.IsEnabled = false;
        modalLayer.Visibility = Visibility.Visible;
        var tcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _modalCompletion = tcs;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            modalInput.Focus();
            modalInput.SelectAll();
        }), DispatcherPriority.Input);
        bool accepted;
        try { accepted = await tcs.Task; }
        finally
        {
            modalLayer.Visibility = Visibility.Collapsed;
            sidebarLayer.IsEnabled = true;
            libraryLayer.IsEnabled = true;
            playerPage.IsEnabled = true;
            _modalCompletion = null;
        }
        return accepted ? modalInput.Text.Trim() : null;
    }

    private void OnModalOk(object sender, RoutedEventArgs e) => _modalCompletion?.TrySetResult(true);
    private void OnModalCancel(object sender, RoutedEventArgs e) => _modalCompletion?.TrySetResult(false);

    internal void DebugShowPrompt() => _ = ShowPromptAsync("新建歌单", "新建歌单", "之后可以右键歌单重命名、换封面");

    /// <summary>In-app glass replacement for PlaylistPickerWindow when GlassUi is on.</summary>
    private async Task<Playlist?> ShowPlaylistPickerAsync(string songTitle)
    {
        pickerTitle.Text = "添加到歌单";
        pickerSong.Text = songTitle;
        pickerRows.Children.Clear();
        foreach (var playlist in _player.Playlists)
        {
            var name = new TextBlock { Text = playlist.Name, FontSize = 13 };
            var sub = new TextBlock
            {
                Text = playlist.CountText,
                FontSize = 11,
                Margin = new Thickness(0, 3, 0, 0),
                Foreground = (Brush)FindResource("TextFaintBrush"),
            };
            var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
            stack.Children.Add(name);
            stack.Children.Add(sub);
            var button = new Button
            {
                Content = stack,
                Style = (Style)FindResource("GhostButton"),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                HorizontalAlignment = HorizontalAlignment.Stretch,
                Margin = new Thickness(0, 0, 0, 8),
                Padding = new Thickness(14, 10, 14, 10),
            };
            var chosen = playlist;
            button.Click += (_, _) => _pickerCompletion?.TrySetResult(chosen);
            pickerRows.Children.Add(button);
        }

        sidebarLayer.IsEnabled = false;
        libraryLayer.IsEnabled = false;
        playerPage.IsEnabled = false;
        pickerLayer.Visibility = Visibility.Visible;
        var tcs = new TaskCompletionSource<Playlist?>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pickerCompletion = tcs;
        Playlist? result;
        try { result = await tcs.Task; }
        finally
        {
            pickerLayer.Visibility = Visibility.Collapsed;
            sidebarLayer.IsEnabled = true;
            libraryLayer.IsEnabled = true;
            playerPage.IsEnabled = true;
            _pickerCompletion = null;
        }
        return result;
    }

    private void OnPickerCancel(object sender, RoutedEventArgs e) => _pickerCompletion?.TrySetResult(null);

    internal void DebugShowPlaylistPicker() => _ = ShowPlaylistPickerAsync("バケモノの唄");

    /// <summary>QA: route the real MouseEnter event to the button; the control's own hook does the rest.</summary>
    internal bool DebugForceGlassHover(string contentContains)
    {
        var button = FindButtonByContent(this, contentContains);
        if (button == null) return false;
        try
        {
            // The real hover also raises IsMouseOver, which switches the play glyph to white for
            // the clear glass. This synthetic event does not, so mirror that one property here so
            // QA screenshots show what a real pointer will show.
            if (button.Name is "btnPlay" or "btnPlayAll")
                button.Foreground = (Brush)FindResource("PlayButtonHoverForegroundBrush");
            button.RaiseEvent(new MouseEventArgs(Mouse.PrimaryDevice, Environment.TickCount)
            {
                RoutedEvent = Mouse.MouseEnterEvent,
            });
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static Button? FindButtonByContent(DependencyObject root, string contentContains)
    {
        int count = VisualTreeHelper.GetChildrenCount(root);
        for (int i = 0; i < count; i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is Button button &&
                (button.Name == contentContains ||
                 (button.Content is string s && s.Contains(contentContains, StringComparison.Ordinal)) ||
                 (button.Content is TextBlock tb && (tb.Text ?? "").Contains(contentContains, StringComparison.Ordinal))))
                return button;
            var found = FindButtonByContent(child, contentContains);
            if (found != null) return found;
        }
        return null;
    }

    /// <summary>In GlassUi mode a config entry opens the right-hand page instead of a separate window.</summary>
    private bool TryOpenConfigPage(ConfigPageKind kind)
    {
        // The right-side config page layout stays even after retiring the glass look.
        bool configActive = _configPage != null && configHost.Visibility == Visibility.Visible;
        if (configActive && _configPage == kind)
        {
            CloseConfigPage();
            return true;
        }
        // 从主页第一次进入设置页、以及设置页之间互相切换，都走各自的转场。
        OpenConfigPage(kind, configActive ? ConfigOpenEffect.FromSettings : ConfigOpenEffect.FromHome);
        return true;
    }

    private void OpenConfigPage(ConfigPageKind kind, ConfigOpenEffect effect = ConfigOpenEffect.None)
    {
        UserControl? oldView = effect == ConfigOpenEffect.FromSettings ? PrepareConfigPageForSwitch() : null;
        if (oldView == null)
        {
            // Immediate open (startup/QA) or opening from home: clear any old visual first.
            CloseConfigPageImmediate();
            configHost.Visibility = Visibility.Visible;
            configHost.BeginAnimation(OpacityProperty, null);
            configHost.Opacity = 1;
            configHost.IsHitTestVisible = true;
            var initialLift = EnsureLift(configHost);
            initialLift.BeginAnimation(TranslateTransform.YProperty, null);
            initialLift.Y = 0;
        }

        UserControl? view = CreateConfigPage(kind);
        if (view == null)
        {
            CloseConfigPageImmediate();
            return;
        }

        _configView = view;
        _configPage = kind;
        if (oldView != null)
        {
            // 设置页 → 设置页：旧页和新页同时在 configHost 里，旧页先淡出，新页稍后淡入上浮。
            view.BeginAnimation(OpacityProperty, null);
            view.Opacity = 0;
            var newLift = EnsureLift(view);
            newLift.BeginAnimation(TranslateTransform.YProperty, null);
            newLift.Y = 10;
            configHost.Children.Add(view);
            UpdateConfigNav();
            AnimateConfigPageSwitch(oldView, view);
        }
        else
        {
            configHost.Children.Add(view);
            UpdateConfigNav();
            if (effect == ConfigOpenEffect.FromHome && !_cleanUi)
            {
                AnimateConfigPageIn();
            }
            else
            {
                libraryHeader.Visibility = Visibility.Collapsed;
                libraryContent.Visibility = Visibility.Collapsed;
            }
        }

        if (kind == ConfigPageKind.Hotkeys)
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (ReferenceEquals(_configView, view)) view.Focus();
            }), DispatcherPriority.Loaded);
    }

    private UserControl? CreateConfigPage(ConfigPageKind kind)
    {
        switch (kind)
        {
            case ConfigPageKind.Appearance:
            {
                var page = new AppearanceSettingsView(_settings, ApplySettings, ApplyAppearance, ApplyThemeBackdrop);
                page.CloseRequested += CloseConfigPage;
                page.ShowPageCloseButton();
                return page;
            }
            case ConfigPageKind.Spectrum:
            {
                var page = new SpectrumSettingsView(RefreshSpectrumPlacement, _player);
                page.CloseRequested += CloseConfigPage;
                page.ShowPageCloseButton();
                return page;
            }
            case ConfigPageKind.DesktopLyrics:
            {
                var page = new DesktopLyricsSettingsView(_settings, ApplySettings, _player);
                page.CloseRequested += CloseConfigPage;
                return page;
            }
            case ConfigPageKind.Download:
            {
                var page = new DownloadSettingsView(_settings, ApplySettings);
                page.CloseRequested += CloseConfigPage;
                return page;
            }
            case ConfigPageKind.Hotkeys:
            {
                var page = new HotkeySettingsView(_settings, () =>
                {
                    SettingsStore.Save(_settings);
                    return ApplyHotkeys();
                });
                page.CloseRequested += CloseConfigPage;
                _hotkeys.HookEnabled = false;
                _configHotkeysOwned = true;
                return page;
            }
            default:
                return null;
        }
    }

    /// <summary>
    /// 准备「设置页 → 设置页」：保留当前页做淡出，摘掉更早的残留页，并把正在进行的主页/页面动画
    /// 折算到当前页自己的透明度 / 位移上，避免切换时视觉跳一下。返回旧页。
    /// </summary>
    private UserControl? PrepareConfigPageForSwitch()
    {
        UserControl? oldView = _configView;
        if (oldView == null || configHost.Visibility != Visibility.Visible ||
            !configHost.Children.Contains(oldView))
            return null;

        double hostAlpha = Math.Clamp(configHost.Opacity, 0, 1);
        var hostLift = EnsureLift(configHost);
        double hostY = hostLift.Y;

        // 旧回调全部作废，host 自身的动画先落到终点。
        _configAnimGen++;
        configHost.BeginAnimation(OpacityProperty, null);
        configHost.Opacity = 1;
        hostLift.BeginAnimation(TranslateTransform.YProperty, null);
        hostLift.Y = 0;
        configHost.IsHitTestVisible = true;
        ResetLibraryBodyVisuals(show: false);

        // 只留当前页；把 host 上正在进行的那部分透明度 / 位移并进当前页。
        for (int i = configHost.Children.Count - 1; i >= 0; i--)
        {
            if (configHost.Children[i] is not FrameworkElement child) continue;
            if (!ReferenceEquals(child, oldView))
            {
                configHost.Children.RemoveAt(i);
                continue;
            }
            double childAlpha = Math.Clamp(child.Opacity, 0, 1);
            var childLift = EnsureLift(child);
            double childY = childLift.Y;
            child.BeginAnimation(OpacityProperty, null);
            childLift.BeginAnimation(TranslateTransform.YProperty, null);
            child.Opacity = Math.Clamp(hostAlpha * childAlpha, 0, 1);
            childLift.Y = hostY + childY;
        }

        _configView = null;
        _configPage = null;
        ReleaseConfigHotkeys();
        return oldView;
    }

    /// <summary>
    /// 设置页 → 设置页：旧页 150ms 淡出，新页 55ms 后开始 200ms 淡入并上浮归位。
    /// 逻辑上已经切到新页，仅视觉上把旧页多留一会儿。
    /// </summary>
    private void AnimateConfigPageSwitch(UserControl oldView, UserControl newView)
    {
        int gen = ++_configAnimGen;
        configHost.IsHitTestVisible = false;

        var outEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var outDur = new Duration(TimeSpan.FromMilliseconds(150));
        var outAnim = new DoubleAnimation(0, outDur) { EasingFunction = outEase };
        outAnim.Completed += (_, _) =>
        {
            if (gen != _configAnimGen) return;
            if (configHost.Children.Contains(oldView)) configHost.Children.Remove(oldView);
        };
        oldView.BeginAnimation(OpacityProperty, outAnim);

        var delay = TimeSpan.FromMilliseconds(55);
        var inDur = new Duration(TimeSpan.FromMilliseconds(200));
        var inEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fadeIn = new DoubleAnimation(1, inDur)
        {
            EasingFunction = inEase,
            BeginTime = delay,
        };
        fadeIn.Completed += (_, _) =>
        {
            if (gen != _configAnimGen) return;
            newView.BeginAnimation(OpacityProperty, null);
            newView.Opacity = 1;
            var newLift = EnsureLift(newView);
            newLift.BeginAnimation(TranslateTransform.YProperty, null);
            newLift.Y = 0;
            configHost.BeginAnimation(OpacityProperty, null);
            configHost.Opacity = 1;
            configHost.IsHitTestVisible = true;
            if (configHost.Children.Contains(oldView)) configHost.Children.Remove(oldView);
        };
        newView.BeginAnimation(OpacityProperty, fadeIn);
        var liftIn = new DoubleAnimation(0, inDur)
        {
            EasingFunction = inEase,
            BeginTime = delay,
        };
        EnsureLift(newView).BeginAnimation(TranslateTransform.YProperty, liftIn);
    }

    /// <summary>关闭 / 被播放页接管时，把子页面上进行中的淡入淡出停在当前值，让整块一起消失。</summary>
    private void FreezeConfigPageChildAnimations()
    {
        foreach (var item in configHost.Children)
        {
            if (item is not FrameworkElement child) continue;
            double alpha = Math.Clamp(child.Opacity, 0, 1);
            child.BeginAnimation(OpacityProperty, null);
            child.Opacity = alpha;
            var lift = EnsureLift(child);
            double y = lift.Y;
            lift.BeginAnimation(TranslateTransform.YProperty, null);
            lift.Y = y;
        }
    }

    /// <summary>
    /// 主页 → 设置页，和「设置页 → 主页」正好反向：主页标题栏 + 列表先淡出（150ms），
    /// 设置页在 55ms 后淡入并用 200ms 上浮归位。侧栏和播放条原地不动。
    /// </summary>
    private void AnimateConfigPageIn()
    {
        int gen = ++_configAnimGen;

        // 设置页从透明且略低的位置开始；先关掉命中，避免动画途中点到半透明的按钮。
        configHost.BeginAnimation(OpacityProperty, null);
        configHost.Opacity = 0;
        var configLift = EnsureLift(configHost);
        configLift.BeginAnimation(TranslateTransform.YProperty, null);
        configLift.Y = 10;
        configHost.IsHitTestVisible = false;

        // 主页这一层先固定为完整显示，再整组淡出。
        libraryHeader.BeginAnimation(OpacityProperty, null);
        libraryContent.BeginAnimation(OpacityProperty, null);
        libraryHeader.Visibility = Visibility.Visible;
        libraryContent.Visibility = Visibility.Visible;
        libraryHeader.Opacity = 1;
        libraryContent.Opacity = 1;
        var headerLift = EnsureLift(libraryHeader);
        var contentLift = EnsureLift(libraryContent);
        headerLift.BeginAnimation(TranslateTransform.YProperty, null);
        contentLift.BeginAnimation(TranslateTransform.YProperty, null);
        headerLift.Y = 0;
        contentLift.Y = 0;

        int pendingOut = 2;
        Action outStep = () =>
        {
            if (--pendingOut > 0) return;
            if (gen != _configAnimGen) return;
            libraryHeader.BeginAnimation(OpacityProperty, null);
            libraryContent.BeginAnimation(OpacityProperty, null);
            libraryHeader.Opacity = 1;
            libraryContent.Opacity = 1;
            libraryHeader.Visibility = Visibility.Collapsed;
            libraryContent.Visibility = Visibility.Collapsed;
        };

        var outEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var outDur = new Duration(TimeSpan.FromMilliseconds(150));
        foreach (var element in new FrameworkElement[] { libraryHeader, libraryContent })
        {
            var outAnim = new DoubleAnimation(0, outDur) { EasingFunction = outEase };
            outAnim.Completed += (_, _) => outStep();
            element.BeginAnimation(OpacityProperty, outAnim);
        }

        var delay = TimeSpan.FromMilliseconds(55);
        var inDur = new Duration(TimeSpan.FromMilliseconds(200));
        var inEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var fadeIn = new DoubleAnimation(1, inDur)
        {
            EasingFunction = inEase,
            BeginTime = delay,
        };
        fadeIn.Completed += (_, _) =>
        {
            if (gen != _configAnimGen) return;
            configHost.BeginAnimation(OpacityProperty, null);
            configHost.Opacity = 1;
            configLift.BeginAnimation(TranslateTransform.YProperty, null);
            configLift.Y = 0;
            configHost.IsHitTestVisible = true;
        };
        configHost.BeginAnimation(OpacityProperty, fadeIn);
        var liftIn = new DoubleAnimation(0, inDur)
        {
            EasingFunction = inEase,
            BeginTime = delay,
        };
        configLift.BeginAnimation(TranslateTransform.YProperty, liftIn);
    }

    /// <summary>
    /// 设置页 → 主页：和播放页转场同一个三拍原理 —— 设置页 UI 先淡出，共用的背景不动，
    /// 主页的标题栏 + 列表随后淡入并轻轻上浮。逻辑上立即进入主页状态，视觉回调用代号判重。
    /// </summary>
    private void CloseConfigPage()
    {
        if (configHost.Visibility != Visibility.Visible)
        {
            ReleaseConfigHotkeys();
            return;
        }
        if (_configPage == null)
        {
            // 已经在关闭途中：直接落到主页，避免同一段动画叠两层。
            FinishConfigClose(showHome: true);
            return;
        }

        int gen = ++_configAnimGen;
        // 如果主页 → 设置页还没播完就反向关闭，从当前透明度接着淡出，别瞬移到全不透明。
        double configAlpha = configHost.Opacity;
        if (!double.IsFinite(configAlpha)) configAlpha = 1;
        configAlpha = Math.Clamp(configAlpha, 0, 1);
        _configDeferredForPlayer = false;
        _configView = null;
        _configPage = null;
        configHost.IsHitTestVisible = false;
        ReleaseConfigHotkeys();
        UpdateConfigNav();
        // 设置页之间切换还没播完就被关掉时，冻结子页面的透明度，让它们跟整块一起淡出。
        FreezeConfigPageChildAnimations();

        // Clear any stale animation residue so the fade starts from an exact state.
        configHost.BeginAnimation(OpacityProperty, null);
        configHost.Opacity = configAlpha;
        var configLift = EnsureLift(configHost);
        configLift.BeginAnimation(TranslateTransform.YProperty, null);
        configLift.Y = 0;
        libraryHeader.BeginAnimation(OpacityProperty, null);
        libraryContent.BeginAnimation(OpacityProperty, null);
        libraryHeader.Opacity = 1;
        libraryContent.Opacity = 1;
        var headerLift = EnsureLift(libraryHeader);
        var contentLift = EnsureLift(libraryContent);
        headerLift.BeginAnimation(TranslateTransform.YProperty, null);
        contentLift.BeginAnimation(TranslateTransform.YProperty, null);
        headerLift.Y = 0;
        contentLift.Y = 0;

        if (!_cleanUi)
        {
            libraryHeader.Visibility = Visibility.Visible;
            libraryContent.Visibility = Visibility.Visible;
            libraryHeader.Opacity = 0;
            libraryContent.Opacity = 0;
            headerLift.Y = 10;
            contentLift.Y = 10;
        }

        int pending = _cleanUi ? 1 : 3;
        Action step = () =>
        {
            if (--pending > 0) return;
            if (gen != _configAnimGen) return;
            FinishConfigClose(showHome: true);
        };

        var outEase = new CubicEase { EasingMode = EasingMode.EaseOut };
        var outAnim = new DoubleAnimation(0, new Duration(TimeSpan.FromMilliseconds(150)))
        {
            EasingFunction = outEase,
        };
        outAnim.Completed += (_, _) => step();
        configHost.BeginAnimation(OpacityProperty, outAnim);

        if (!_cleanUi)
        {
            // 等设置页退掉一小半再让主页进来，读起来是"旧页退 → 新页浮出"，而不是两张纸硬叠。
            var delay = TimeSpan.FromMilliseconds(55);
            var inDur = new Duration(TimeSpan.FromMilliseconds(200));
            var inEase = new CubicEase { EasingMode = EasingMode.EaseOut };
            var headerIn = new DoubleAnimation(1, inDur)
            {
                EasingFunction = inEase,
                BeginTime = delay,
            };
            headerIn.Completed += (_, _) => step();
            libraryHeader.BeginAnimation(OpacityProperty, headerIn);
            var headerUp = new DoubleAnimation(0, inDur)
            {
                EasingFunction = inEase,
                BeginTime = delay,
            };
            headerLift.BeginAnimation(TranslateTransform.YProperty, headerUp);

            var contentIn = new DoubleAnimation(1, inDur)
            {
                EasingFunction = inEase,
                BeginTime = delay,
            };
            contentIn.Completed += (_, _) => step();
            libraryContent.BeginAnimation(OpacityProperty, contentIn);
            var contentUp = new DoubleAnimation(0, inDur)
            {
                EasingFunction = inEase,
                BeginTime = delay,
            };
            contentLift.BeginAnimation(TranslateTransform.YProperty, contentUp);
        }
    }

    /// <summary>设置页立即关闭并恢复主页；局部换页 / 打断转场 / 收尾都走这里。</summary>
    private void CloseConfigPageImmediate() => FinishConfigClose(showHome: true);

    /// <summary>关到主页的终点：设置页控件从树上摘掉，主页标题栏和列表固定为完全显示。</summary>
    private void FinishConfigClose(bool showHome)
    {
        _configAnimGen++;
        _configDeferredForPlayer = false;
        _configView = null;
        _configPage = null;
        ReleaseConfigHotkeys();
        configHost.BeginAnimation(OpacityProperty, null);
        configHost.Opacity = 1;
        var configLift = EnsureLift(configHost);
        configLift.BeginAnimation(TranslateTransform.YProperty, null);
        configLift.Y = 0;
        configHost.IsHitTestVisible = true;
        configHost.Children.Clear();
        configHost.Visibility = Visibility.Collapsed;
        ResetLibraryBodyVisuals(showHome);
        UpdateConfigNav();
    }

    /// <summary>
    /// 设置页 → 播放页：逻辑上先关掉设置页（释放快捷键钩子、恢复侧栏选中），
    /// 控件留在 configHost 里跟随 libraryLayer 整层淡出；播放页入场完成后再调用
    /// <see cref="FinishDeferredConfigPage"/> 摘掉。
    /// </summary>
    private bool DetachConfigPageForPlayer()
    {
        if (_configPage == null || configHost.Visibility != Visibility.Visible) return false;
        _configAnimGen++;
        _configView = null;
        _configPage = null;
        ReleaseConfigHotkeys();
        configHost.BeginAnimation(OpacityProperty, null);
        configHost.Opacity = 1;
        var configLift = EnsureLift(configHost);
        configLift.BeginAnimation(TranslateTransform.YProperty, null);
        configLift.Y = 0;
        configHost.IsHitTestVisible = false;
        FreezeConfigPageChildAnimations();
        ResetLibraryBodyVisuals(show: false);
        _configDeferredForPlayer = true;
        UpdateConfigNav();
        return true;
    }

    /// <summary>延后清理：设置页已经随旧画面淡完，摘掉控件并恢复主页的可见状态。</summary>
    private void FinishDeferredConfigPage()
    {
        if (!_configDeferredForPlayer) return;
        _configDeferredForPlayer = false;
        _configAnimGen++;
        configHost.BeginAnimation(OpacityProperty, null);
        configHost.Opacity = 1;
        var configLift = EnsureLift(configHost);
        configLift.BeginAnimation(TranslateTransform.YProperty, null);
        configLift.Y = 0;
        configHost.IsHitTestVisible = true;
        configHost.Children.Clear();
        configHost.Visibility = Visibility.Collapsed;
        ResetLibraryBodyVisuals(show: true);
    }

    private static TranslateTransform EnsureLift(FrameworkElement element)
    {
        if (element.RenderTransform is TranslateTransform lift) return lift;
        lift = new TranslateTransform();
        element.RenderTransform = lift;
        return lift;
    }

    /// <summary>主页标题栏 / 列表：停掉动画、归位、按参数显示或收起。</summary>
    private void ResetLibraryBodyVisuals(bool show)
    {
        foreach (var element in new FrameworkElement[] { libraryHeader, libraryContent })
        {
            element.BeginAnimation(OpacityProperty, null);
            element.Opacity = 1;
            var lift = EnsureLift(element);
            lift.BeginAnimation(TranslateTransform.YProperty, null);
            lift.Y = 0;
            element.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void ReleaseConfigHotkeys()
    {
        if (!_configHotkeysOwned) return;
        _hotkeys.HookEnabled = true;
        _configHotkeysOwned = false;
    }

    /// <summary>Paints the sidebar selection: local/online normally, or the open config page.</summary>
    private void UpdateConfigNav()
    {
        var transparent = (Brush)FindResource("TransparentButtonBrush");
        var active = (Brush)FindResource("NavActiveBrush");
        var buttons = new[] { btnOpenAppearance, btnOpenSpectrum, btnOpenSettings, btnOpenDownload, btnOpenHotkeys };
        var kinds = new[]
        {
            ConfigPageKind.Appearance, ConfigPageKind.Spectrum, ConfigPageKind.DesktopLyrics,
            ConfigPageKind.Download, ConfigPageKind.Hotkeys,
        };
        for (int i = 0; i < buttons.Length; i++)
            buttons[i].Background = _configPage == kinds[i] ? active : transparent;
        if (_configPage != null)
        {
            btnLocal.Background = transparent;
            btnOnline.Background = transparent;
        }
        else
        {
            btnLocal.Background = _libraryActive ? active : transparent;
            btnOnline.Background = _player.IsOnlineView ? active : transparent;
        }
    }

    private void OnOpenSettingsClick(object sender, RoutedEventArgs e)
    {
        if (TryOpenConfigPage(ConfigPageKind.DesktopLyrics)) return;
        OpenSettings();
    }

    /// <summary>侧栏的检查更新：更新源随包发布（update-feed.txt 或编译时烘进去），
    /// 用户自己填过设置就用设置的。</summary>
    private void OnCheckUpdateClick(object sender, RoutedEventArgs e) => _ = CheckUpdateFromSidebarAsync();

    private async Task CheckUpdateFromSidebarAsync()
    {
        if (txtUpdateHint == null || btnCheckUpdate == null) return;
        var feeds = Services.UpdateService.ResolveFeeds(_settings.UpdateFeed);
        if (feeds.Count == 0)
        {
            txtUpdateHint.Text = "未设置更新源";
            return;
        }
        btnCheckUpdate.IsEnabled = false;
        txtUpdateHint.Text = "检查中…";
        try
        {
            var (manifest, feed) = await Services.UpdateService.CheckAnyAsync(feeds);
            if (manifest == null)
            {
                // Say why: "找不到 latest.json" used to cover a timeout, a 404 and a broken feed alike.
                var reason = Services.UpdateService.LastFailure;
                txtUpdateHint.Text = reason == null ? "没有可用的更新源" : "检查失败：" + reason;
                txtUpdateHint.ToolTip = string.Join("\n", feeds);
                return;
            }
            txtUpdateHint.ToolTip = feed;
            string current = Services.UpdateService.CurrentVersion;
            if (!Services.UpdateService.IsNewerThanCurrent(manifest))
            {
                txtUpdateHint.Text = $"已是最新 {current}";
                return;
            }
            var answer = MessageBox.Show(this,
                $"发现新版本 {manifest.Version}（当前 {current}）\n\n{manifest.Notes}\n\n下载并重启更新？",
                "检查更新", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK)
            {
                txtUpdateHint.Text = manifest.Version + " 可更新";
                return;
            }
            // 安装版（Inno Setup）：下载完整安装包 → 校验 → 静默安装，安装包自己拉起新版本。
            if (!Services.AppPaths.IsPortable && !string.IsNullOrWhiteSpace(manifest.Setup))
            {
                if (!Services.UpdateService.VerifySetupSignature(manifest, Services.VersionStore.HmacKey()))
                {
                    txtUpdateHint.Text = "安装包清单签名不对，已放弃更新";
                    return;
                }
                var setupProgress = new Progress<double>(p => txtUpdateHint.Text = $"下载安装包 {p * 100:0}%");
                txtUpdateHint.Text = "下载安装包 0%";
                var setup = await Services.UpdateService.FetchSetupAsync(feed, manifest, setupProgress);
                txtUpdateHint.Text = "正在安装…";
                Services.UpdateService.LaunchSetup(setup);
                _forceExit = true;
                Application.Current.Shutdown();
                return;
            }
            if (Services.VersionStore.Enabled)
            {
                // 版本目录布局：只新增 versions\vX 并原子切指针，绝不覆盖正在运行的文件。
                var progressInstall = new Progress<double>(p => txtUpdateHint.Text = $"下载中 {p * 100:0}%");
                txtUpdateHint.Text = "下载中 0%";
                var installed = await Services.UpdateService.InstallAsync(feed, manifest, progressInstall);
                txtUpdateHint.Text = $"正在重启到 {installed}…";
                var launcher = Services.Layout.LauncherPath;
                if (System.IO.File.Exists(launcher)) System.Diagnostics.Process.Start(launcher);
                _forceExit = true;
                Application.Current.Shutdown();
                return;
            }

            var progress = new Progress<double>(p => txtUpdateHint.Text = $"下载中 {p * 100:0}%");
            var zip = await Services.UpdateService.FetchAsync(feed, manifest, progress);
            txtUpdateHint.Text = "正在重启更新…";
            Services.UpdateService.ApplyAndRestart(zip);
            _forceExit = true;
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            txtUpdateHint.Text = "更新失败：" + ex.GetType().Name;
        }
        finally
        {
            btnCheckUpdate.IsEnabled = true;
        }
    }

    private SpectrumWindow? _spectrumWindow;

    private void OnOpenSpectrumClick(object sender, RoutedEventArgs e)
    {
        if (TryOpenConfigPage(ConfigPageKind.Spectrum)) return;
        if (_spectrumWindow is { IsVisible: true })
        {
            _spectrumWindow.Activate();
            return;
        }
        _spectrumWindow = new SpectrumWindow(RefreshSpectrumPlacement, _player) { Owner = this };
        _spectrumWindow.Closed += (_, _) => _spectrumWindow = null;
        _spectrumWindow.Show();
    }

    /// <summary>频谱设置窗改过参数之后调：重新挂一次层，再重跑一遍调色（面板透明度跟着层走）。</summary>
    internal void RefreshSpectrumPlacement()
    {
        ApplySpectrumLayer();
        ApplyAppearance();
    }

    private AppearanceWindow? _appearanceWindow;

    private void OnOpenAppearanceClick(object sender, RoutedEventArgs e)
    {
        if (TryOpenConfigPage(ConfigPageKind.Appearance)) return;
        if (_appearanceWindow is { IsVisible: true })
        {
            _appearanceWindow.Activate();
            return;
        }
        _appearanceWindow = new AppearanceWindow(_settings, ApplySettings, ApplyAppearance, ApplyThemeBackdrop) { Owner = this };
        _appearanceWindow.Closed += (_, _) => _appearanceWindow = null;
        _appearanceWindow.Show();
    }

    private void OpenSettings()
    {
        if (_settingsWindow is { IsVisible: true })
        {
            _settingsWindow.Activate();
            return;
        }
        _settingsWindow = new SettingsWindow(_settings, ApplySettings, _player);
        _settingsWindow.Closed += (_, _) => { _settingsWindow = null; UpdateOverlayForFocus(); };
        _settingsWindow.Activated += (_, _) => UpdateOverlayForFocus();
        _settingsWindow.Deactivated += (_, _) => UpdateOverlayForFocus();
        _settingsWindow.Show();
    }

    private DownloadWindow? _downloadWindow;

    private void OnOpenDownloadClick(object sender, RoutedEventArgs e)
    {
        if (TryOpenConfigPage(ConfigPageKind.Download)) return;
        OpenDownloadSettings();
    }

    /// <summary>下载与存储 sits on its own — the user explicitly did not want the download folder
    /// buried in the desktop-lyrics window.</summary>
    private void OpenDownloadSettings()
    {
        if (_downloadWindow is { IsVisible: true })
        {
            _downloadWindow.Activate();
            return;
        }
        _downloadWindow = new DownloadWindow(_settings, ApplySettings) { Owner = this };
        _downloadWindow.Closed += (_, _) => _downloadWindow = null;
        _downloadWindow.Show();
    }

    /// <summary>QA: the download settings window, so it can be screenshotted.</summary>
    internal DownloadWindow? DebugDownloadWindow => _downloadWindow;

    internal void DebugOpenDownloadSettings() => OpenDownloadSettings();

    private DispatcherTimer? _settingsSaveTimer;
    private string _themeSignature = "";

    /// <summary>停手 400 ms 才写盘：拖滑条时每帧写一次 config 会卡。</summary>
    private void ScheduleSettingsSave()
    {
        if (_settingsSaveTimer == null)
        {
            _settingsSaveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
            _settingsSaveTimer.Tick += (_, _) =>
            {
                _settingsSaveTimer!.Stop();
                SettingsStore.Save(_settings);
            };
        }
        _settingsSaveTimer.Stop();
        _settingsSaveTimer.Start();
    }

    private void ApplySettings(AppSettings settings)
    {
        ScheduleSettingsSave();

        // 顺序很关键，而且必须在这段代码的**最前面**：ShowDesktopLyrics() 本身就会
        // `_desktop.ApplySettings(_settings)`，把新透视先灌给桌面歌词 —— 那样出场快照拍到的
        // 已经是翻转后的画面（用户看到的"消失的时候透视就已经变了"）。
        // 所以先拍快照（旧透视），再让后面的任何一步把新透视应用下去。
        if (_lastLyricMirror != settings.LyricMirror)
        {
            _lastLyricMirror = settings.LyricMirror;
            _desktop?.PlayFlipSpin();
        }

        SetLyricsCheckbox(settings.Enabled);
        if (settings.Enabled) ShowDesktopLyrics();
        else _desktop?.Hide();
        _desktop?.ApplySettings(settings);
        _nowPlayingView?.RefreshFromSettings();
        // The 下载与存储 window edits the cookie/quality too, so the API client has to follow it.
        ApplyNeteaseSettings();
        // 封面不透明度 / 背景暗度**不在签名里**：它们只改一层 alpha。放进签名的话拖一下就要重跑整套
        // 配色（换 Background、换全部画刷、重写图片尺寸），分层窗口每帧重画整块屏幕 —— 用户看到的
        // 就是「调背景暗度时整个屏幕在闪」。这两个值走下面的 ApplyThemeBackdrop()。
        string signature = $"{settings.ThemeImage}|{settings.ThemeAccent}|{settings.ThemeSurface}|{Services.SpectrumOptions.Global.Layer}|{Services.SpectrumOptions.Global.PanelSeeThrough}";
        if (signature != _themeSignature)
        {
            _themeSignature = signature;
            ApplyAppearance();
        }
        // 背景色自己的不透明度不需要重排图片和配色几何；只重刷 palette 里的面板 alpha。
        if (double.IsNaN(_surfaceOpacityApplied) ||
            Math.Abs(settings.SurfaceOpacity - _surfaceOpacityApplied) > 0.01)
            ApplySurfaceOpacity();
        // 封面磨砂 + 背景色磨砂合成同一个模糊半径；任一滑条改变都要重落到背景模糊层。
        if (Math.Abs(EffectiveBackdropBlur() - _themeBlurApplied) > 0.01) ApplyThemeBlur();
        ApplyThemeBackdrop();
        UpdateOverlayForFocus();
    }

    private double _themeBlurApplied = double.NaN;
    private double _themeScrimApplied = double.NaN;
    private double _themeOpacityApplied = double.NaN;
    private double _surfaceOpacityApplied = double.NaN;

    /// <summary>
    /// 模糊半径：封面自己的磨砂 + 背景色层还能透出封面时追加的磨砂。背景色不透明度 0% 时
    /// 颜色层完全不可见，背景磨砂必须不生效；100% 时封面被完全盖住，同样不会用到背景磨砂。
    /// </summary>
    private double EffectiveBackdropBlur()
    {
        double cover = Math.Clamp(_settings.ThemeBlur, 0, 60);
        bool colorLayerShowsBackdrop = Services.Palette.SurfaceEnabled(_settings.ThemeSurface) &&
                                       _settings.SurfaceOpacity > 0.01 &&
                                       _settings.SurfaceOpacity < 99.99;
        double surface = colorLayerShowsBackdrop ? Math.Clamp(_settings.SurfaceBlur, 0, 60) : 0;
        return Math.Clamp(cover + surface, 0, 120);
    }

    /// <summary>
    /// 背景色不透明度变了，只重刷 palette 里那组面板 brush 的 alpha；不重新加载图片、不重算几何，
    /// 所以拖动该滑块比整套 ApplyAppearance 轻得多。
    /// </summary>
    private void ApplySurfaceOpacity()
    {
        bool glassUi = _settings.GlassUi;
        string raw = (_settings.ThemeImage ?? "").Trim();
        bool coverMode = _coverBackdropOverride ||
                         string.Equals(raw, Services.Palette.CoverToken, StringComparison.OrdinalIgnoreCase) ||
                         (glassUi && raw.Length == 0);
        string path = !coverMode && raw.Length > 0 && System.IO.File.Exists(raw) ? raw : "";
        bool photo = coverMode || path.Length > 0;
        Services.Palette.Apply(_settings.ThemeAccent, _settings.ThemeSurface, photo, 0xFF, glassUi,
            _settings.SurfaceOpacity);
        _surfaceOpacityApplied = Math.Clamp(_settings.SurfaceOpacity, 0, 100);
        // 分层窗口下背景色 alpha 降下来要立刻露出桌面；普通窗口只能等界面安排的重启。
        bool wantSeeThrough = Services.WindowChromePolicy.NeedsLayeredWindow(_settings);
        _seeThrough = wantSeeThrough && _glassMode;
        Background = _seeThrough
            ? new SolidColorBrush(Color.FromArgb(1, 0, 0, 0))
            : (Brush)FindResource("WindowWashBrush");
        UpdateConfigNav();
        UpdatePictureInk();
    }

    /// <summary>
    /// 封面不透明度 + 背景暗度：只动两层 alpha，再顺手复核一次文字颜色。拖动时每帧都走这里，
    /// 成本是两次属性赋值，不会碰到配色表和窗口 Background。
    /// </summary>
    internal void ApplyThemeBackdrop()
    {
        double opacity = Math.Clamp(_settings.ThemeOpacity, 0, 100) / 100.0;
        bool changed = false;
        // NaN != NaN：初值是 NaN，比较永远是 false —— 那样启动时这一整段都不会执行（暗度要等
        // 动一下滑块才生效）。所以先判 NaN。
        if (double.IsNaN(_themeOpacityApplied) || Math.Abs(opacity - _themeOpacityApplied) > 0.002)
        {
            _themeOpacityApplied = opacity;
            themeBackdrop.Opacity = opacity;
            changed = true;
        }
        // 背景暗度只压**封面背景**：纯色和透明下它不是「把颜色调暗」的开关，用户要的是
        // 「有封面时才压一层黑」——没图就彻底不画。
        double scrim = themeImage.Source != null ? Math.Clamp(_settings.ThemeScrim, 0, 100) / 100.0 : 0;
        if (double.IsNaN(_themeScrimApplied) || Math.Abs(scrim - _themeScrimApplied) > 0.002)
        {
            _themeScrimApplied = scrim;
            if (themeScrim != null) themeScrim.Opacity = scrim;
            changed = true;
        }
        if (changed)
        {
            UpdatePictureInk();
        }
        ScheduleGhostBackdropPrewarm();
        ScheduleSettingsSave();
    }

    /// <summary>
    /// 本窗口的文字颜色。有背景图 → 按图（含面板 alpha、不透明度、背景暗度）算；
    /// 透明背景又没有图 → 字直接浮在桌面上，一律白字。
    /// </summary>
    private void UpdatePictureInk()
    {
        // In-app glass uses a fixed light ink set: translucent surfaces can sit over a bright or dark
        // cover, and flipping the whole UI's text to dark on a bright cover would fight the glass.
        if (_settings.GlassUi)
        {
            Services.Palette.ClearInk(this);
            return;
        }
        string raw = (_settings.ThemeImage ?? "").Trim();
        bool picture = _coverBackdropOverride ||
                       string.Equals(raw, Services.Palette.CoverToken, StringComparison.OrdinalIgnoreCase) ||
                       (raw.Length > 0 && System.IO.File.Exists(raw));
        var bitmap = picture ? themeImage.Source as BitmapSource : null;
        Services.Palette.ApplyPictureInk(this, _settings.ThemeSurface, Services.Palette.LastPlate,
            bitmap != null ? BackdropLumForPalette(bitmap) : double.NaN);
    }

    /// <summary>封面磨砂（加上背景色磨砂）落到背景的模糊层；只改 Effect / overscan 贴图，不重跑配色。</summary>
    private void ApplyThemeBlur()
    {
        double blur = EffectiveBackdropBlur();
        if (Math.Abs(blur - _themeBlurApplied) < 0.01) return;
        _themeBlurApplied = blur;
        ApplyThemeImageGeometry(blur);
    }

    /// <summary>
    /// The window backdrop is a "fill and crop" picture. The central framing must stay identical no
    /// matter what the blur radius is; the blur pass uses a centre tile plus FlipXY mirrored tiles
    /// as an overscan ring (themeBlurFill), so WPF's blur edge fade never reaches the visible window
    /// edges and the picture is not zoomed by the padding. With blur = 0 the normal Image is shown.
    /// </summary>
    private void ApplyThemeImageGeometry(double blur)
    {
        // On the first custom backdrop image this can be called before the blur field is known
        // (NaN). Math.Max(16, NaN) is NaN, and a NaN Margin is rejected as "Auto" by WPF.
        if (double.IsNaN(blur) || double.IsInfinity(blur)) blur = 0;
        if (themeImage.Source is not BitmapSource bmp || bmp.PixelWidth <= 0 || bmp.PixelHeight <= 0)
        {
            themeBlurFill.Visibility = Visibility.Collapsed;
            themeBlurFill.Fill = null;
            themeImage.Visibility = Visibility.Visible;
            themeImage.Effect = null;
            _geomLog = "no-src";
            return;
        }
        double w = ActualWidth > 4 ? ActualWidth
            : (themeBackdrop.ActualWidth > 4 ? themeBackdrop.ActualWidth : (Width > 4 ? Width : 0));
        double h = ActualHeight > 4 ? ActualHeight
            : (themeBackdrop.ActualHeight > 4 ? themeBackdrop.ActualHeight : (Height > 4 ? Height : 0));
        if (w < 4 || h < 4)
        {
            _geomLog = $"tiny w={w:0.0} h={h:0.0}";
            return;
        }
        // 取景统一走 BackdropBlur.CoverSize：窗口多大，就把封面放大到刚好盖满窗口。
        var cover = Controls.BackdropBlur.CoverSize(bmp, w, h);
        double width = cover.Width, height = cover.Height;
        bool resize = double.IsNaN(themeImage.Width) || double.IsNaN(themeImage.Height)
            || Math.Abs(themeImage.Width - width) > 0.5 || Math.Abs(themeImage.Height - height) > 0.5;
        if (resize)
        {
            themeImage.Width = width;
            themeImage.Height = height;
        }
        if (themeImage.Stretch != Stretch.Fill) themeImage.Stretch = Stretch.Fill;
        themeImage.Margin = new Thickness(0);

        if (blur <= 0.5)
        {
            themeBlurFill.Visibility = Visibility.Collapsed;
            themeBlurFill.Fill = null;
            themeBlurFill.Effect = null;
            themeImage.Visibility = Visibility.Visible;
            themeImage.Effect = null;
            _geomLog = $"sharp {width:0}x{height:0} (window {w:0}x{h:0})";
            return;
        }

        // The BlurEffect fades to transparent towards its own bitmap edge; a window-sized image
        // therefore leaves a soft vertical gradient at the left/right window edges (worse with larger
        // radii). Instead of scaling the picture up, tile the *same* centre crop with FlipXY outside
        // the window: the visible tile has exactly the old framing, and the blur samples a mirrored
        // continuation instead of transparent pixels. A centre tile of w×h sits exactly over the
        // window (offset = pad inside the oversized rectangle).
        double pad = Math.Max(24, blur * 3 + 24);
        double cropW = Math.Min(1.0, w / Math.Max(1, width));
        double cropH = Math.Min(1.0, h / Math.Max(1, height));
        var viewbox = new Rect((1 - cropW) / 2, (1 - cropH) / 2, cropW, cropH);
        var brush = new ImageBrush(bmp)
        {
            ViewboxUnits = BrushMappingMode.RelativeToBoundingBox,
            Viewbox = viewbox,
            Stretch = Stretch.Fill,
            TileMode = TileMode.FlipXY,
            ViewportUnits = BrushMappingMode.Absolute,
            Viewport = new Rect(pad, pad, w, h),
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top,
        };
        brush.Freeze();
        themeBlurFill.Fill = brush;
        themeBlurFill.Width = w + pad * 2;
        themeBlurFill.Height = h + pad * 2;
        themeBlurFill.Margin = new Thickness(0);
        themeBlurFill.Effect = new System.Windows.Media.Effects.BlurEffect
        {
            Radius = blur,
            RenderingBias = System.Windows.Media.Effects.RenderingBias.Performance,
        };
        themeBlurFill.Visibility = Visibility.Visible;
        themeImage.Visibility = Visibility.Collapsed;
        themeImage.Effect = null;
        _geomLog = $"blur tile {w:0}x{h:0} pad={pad:0}";
    }

    private string _geomLog = "";

    /// <summary>QA: whether the window is in see-through (layered) mode.</summary>
    public bool DebugSeeThrough => _glassMode && _seeThrough;

    private bool _seeThrough;

    /// <summary>Recolours the whole window from the theme colour and rebuilds the backdrop. The
    /// backdrop can be a photo on disk or "当前歌曲封面", which follows the playing track.</summary>
    public void ApplyAppearance()
    {
        string raw = (_settings.ThemeImage ?? "").Trim();
        bool glassUi = _settings.GlassUi;
        // New in-app glass always keeps a cover behind the UI. If the user has no background image
        // configured, fall back to the playing track's cover without rewriting their setting.
        bool coverMode = _coverBackdropOverride ||
                         string.Equals(raw, Services.Palette.CoverToken, StringComparison.OrdinalIgnoreCase) ||
                         (glassUi && raw.Length == 0);
        string path = !coverMode && raw.Length > 0 && System.IO.File.Exists(raw) ? raw : "";
        bool photo = coverMode || path.Length > 0;
        // The picture has to be resolved *before* the palette: the ink colour is chosen from what is
        // actually behind the text, and with 背景色=透明 the panels paint nothing at all — the photo is
        // then the whole background (user: 背景较深时字体要变白，不然看不清).
        if (coverMode)
        {
            _themeImagePath = null;
            SetThemeImage(_player.Current?.Cover);
        }
        else if (path != _themeImagePath ||
                 (path.Length == 0 && (themeImage.Source != null || _themeCover != null)))
        {
            _themeImagePath = path;
            SetThemeImage(path.Length == 0 ? null : LoadBitmap(path));
        }
        // 频谱已固定浮在界面之上，不再夹在壁纸和面板之间，所以面板不再为它让出透明。
        Services.Palette.Apply(_settings.ThemeAccent, _settings.ThemeSurface, photo, 0xFF, glassUi,
            _settings.SurfaceOpacity);
        _surfaceOpacityApplied = Math.Clamp(_settings.SurfaceOpacity, 0, 100);
        // 桌面真的需要透出来时才用分层窗口（透明模式，或背景色半透明且没有封面填满）。这个属性
        // 只能在窗口创建前决定，所以模式变化要重启。若现在还不是分层窗口，这里先不透明并提示；
        // 界面里改不透明度/封面时会自动安排重启。
        bool wantSeeThrough = Services.WindowChromePolicy.NeedsLayeredWindow(_settings);
        _seeThrough = wantSeeThrough && _glassMode;
        // Same 1/255 trick as in the constructor: 0 would make the whole window click-through.
        Background = _seeThrough
            ? new SolidColorBrush(Color.FromArgb(1, 0, 0, 0))
            : (Brush)FindResource("WindowWashBrush");
        if (wantSeeThrough && !_glassMode && !glassUi)
            ShowToast("透明/半透明背景需要重启后生效");
        // The nav chip and the toolbar keep brush instances, not bindings, so they have to be handed
        // the new palette by hand or they would stay on the colour they were built with.
        UpdateConfigNav();

        double opacity = Math.Clamp(_settings.ThemeOpacity, 0, 100) / 100.0;
        themeBackdrop.Opacity = opacity;
        _themeOpacityApplied = opacity;
        // 背景暗度：和播放页的「背景暗度」一样，就是一层黑压在壁纸上。
        // 只有真在显示封面/背景图时才铺这层黑；纯色、透明一律不画（用户要求）。
        // 注意判据是 **主题图有没有位图**，不是「背景图模式是不是跟随封面」：跟随封面但还没播放
        // 时 photo=true、位图是 null，那时铺黑就等于给整个窗口盖一层纱（用户：启动那一刻暗度生效了）。
        _themeScrimApplied = themeImage.Source != null ? Math.Clamp(_settings.ThemeScrim, 0, 100) / 100.0 : 0;
        if (themeScrim != null) themeScrim.Opacity = _themeScrimApplied;
        // 文字颜色只在这一个窗口里改：其他窗口（设置/频谱/菜单）自己画浅色面板，跟着 背景色 才对。
        UpdatePictureInk();

        double blur = EffectiveBackdropBlur();
        ApplyThemeImageGeometry(blur);
        _themeBlurApplied = blur;
        // At OnLoaded the window has no measured size yet, so the geometry above bails out; redo it once
        // layout is done (this is also what makes the first frame already un-zoomed).
        Dispatcher.BeginInvoke(new Action(() => ApplyThemeImageGeometry(EffectiveBackdropBlur())),
            System.Windows.Threading.DispatcherPriority.Loaded);
    }

    /// <summary>
    /// What the panels are actually composited over when a picture is the backdrop: the photo's own
    /// luminance, mixed with the window wash by 封面不透明度 and darkened by 背景暗度 (that scrim is a
    /// plain black layer at <c>ThemeScrim</c>%). Passed to <see cref="Services.Palette.Apply"/> so the
    /// text can flip to white on a dark picture instead of staying on the colour-picker's ink.
    /// </summary>
    private double BackdropLumForPalette(BitmapSource? image)
    {
        double lum = Services.Palette.BackdropLuminance(image);
        double opacity = Math.Clamp(_settings.ThemeOpacity, 0, 100) / 100.0;
        var surface = Services.Palette.Parse(
            Services.Palette.Normalize(_settings.ThemeSurface, Services.Palette.DefaultSurface));
        lum = lum * opacity + Services.Palette.RelativeLuminance(surface) * (1 - opacity);
        return lum * (1 - Math.Clamp(_settings.ThemeScrim, 0, 100) / 100.0);
    }

    /// <summary>Song-cover backdrops change with the track, so this runs on every track change.</summary>
    private void RefreshCoverBackdrop()
    {
        string raw = (_settings.ThemeImage ?? "").Trim();
        bool followsCover = _coverBackdropOverride ||
                            string.Equals(raw, Services.Palette.CoverToken, StringComparison.OrdinalIgnoreCase) ||
                            (_settings.GlassUi && raw.Length == 0);
        if (!followsCover) return;
        SetThemeImage(_player.Current?.Cover);
        if (!_settings.GlassUi)
        {
            // A new cover is a new brightness: re-run the palette so the ink follows the picture.
            // Glass mode uses a fixed light ink set, so it does not need this extra palette pass.
            ApplyAppearance();
        }
    }

    private BitmapSource? _themeCover;

    private void SetThemeImage(BitmapSource? source)
    {
        if (ReferenceEquals(_themeCover, source) && themeImage.Source == source) return;
        _themeCover = source;
        themeImage.Source = source;
        // 背景暗度只在有图时才有意义：图是异步到的（封面要等网络/解码），所以每次拿到图都
        // 重新走一遍这段，否则启动时保存的暗度要等到动一下滑块才生效。
        ApplyThemeBackdrop();
        // The cover-mode backdrop arrives *after* layout (it is loaded from disk / the network), so the
        // geometry pass in ApplyAppearance always bailed with "no-src" and the image kept whatever size
        // the previous track had. Re-run it here once the bitmap actually exists.
        ApplyThemeImageGeometry(_themeBlurApplied);
        ScheduleGhostBackdropPrewarm();
    }

    private static BitmapSource? LoadBitmap(string path)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(path);
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>QA: switch the backdrop to "playing track's cover" in memory only — the settings
    /// file is left untouched so a screenshot run never changes what the user sees next start.</summary>
    internal void DebugUseCoverBackdrop()
    {
        _coverBackdropOverride = true;
        ApplyAppearance();
    }

    /// <summary>QA: run the exact path the 界面外观 sliders use (ApplySettings, not ApplyAppearance) —
    /// that difference is what hid the 背景磨砂 slider doing nothing.</summary>
    internal void DebugApplySettings() => ApplySettings(_settings);

    /// <summary>QA: what the active backdrop image's effect actually is.</summary>
    internal string DebugThemeEffect() =>
        (themeBlurFill.Visibility == Visibility.Visible ? themeBlurFill.Effect : themeImage.Effect) switch
        {
            System.Windows.Media.Effects.BlurEffect b => $"blur r={b.Radius:0.##}",
            null => "none",
            _ => "other",
        };

    /// <summary>QA: render the backdrop image on its own (effect included) so a blur radius can be
    /// measured in pixels, without whatever the window paints on top of it.</summary>
    internal string DebugSaveThemeImage(string path)
    {
        int w = (int)Math.Round(themeImage.ActualWidth), h = (int)Math.Round(themeImage.ActualHeight);
        if (themeImage.Source == null) return $"src=null size={w}x{h}";
        if (w < 8 || h < 8) return $"src={themeImage.Source.Width}x{themeImage.Source.Height} size={w}x{h}";
        var rtb = new System.Windows.Media.Imaging.RenderTargetBitmap(w, h, 96, 96,
            System.Windows.Media.PixelFormats.Pbgra32);
        rtb.Render(themeImage);
        var encoder = new System.Windows.Media.Imaging.PngBitmapEncoder();
        encoder.Frames.Add(System.Windows.Media.Imaging.BitmapFrame.Create(rtb));
        using (var stream = System.IO.File.Create(path)) encoder.Save(stream);
        return $"src={themeImage.Source.Width}x{themeImage.Source.Height} size={w}x{h} effect={DebugThemeEffect()}";
    }

    /// <summary>QA only: pretend "当前歌曲封面" is the chosen backdrop without touching settings.</summary>
    private bool _coverBackdropOverride;

    /// <summary>QA: what the window is actually painting for the playing track's artwork.</summary>
    internal string DebugCoverState() =>
        $"current='{_player.Current?.DisplayTitle}' " +
        $"cover={(_player.Current?.Cover != null ? "bitmap" : "null")} " +
        $"coverUrl={(_player.Current?.CoverUrl != null ? "url" : "none")} " +
        $"barCover={(imgCover.Source != null ? "bitmap" : "null")} " +
        $"backdrop={(themeImage.Source != null ? "bitmap" : "null")} " +
        $"coverMode={_coverBackdropOverride || string.Equals((_settings.ThemeImage ?? "").Trim(), Services.Palette.CoverToken, StringComparison.OrdinalIgnoreCase)}";

    /// <summary>QA: state of the drag layer frame by frame, so a landing hitch can be traced.</summary>
    internal string DebugDropState()
    {
        string ghost = _ghost == null
            ? "none"
            : $"top={Canvas.GetTop(_ghost) + (_ghostShift?.Y ?? 0):0} op={_ghost.Opacity:0.00} h={_ghost.ActualHeight:0}";
        int animated = 0;
        foreach (var song in _view)
        {
            if (lstSongs.ItemContainerGenerator.ContainerFromItem(song) is ListBoxItem item &&
                item.RenderTransform is TranslateTransform t && Math.Abs(t.Y) > 0.5)
                animated++;
        }
        return $"ghost={ghost} insert={_insertIndex} rows={_view.Count} sliding={animated} " +
               $"listOpacity={lstSongs.Opacity:0.00} gap={_gapOpen:0} " +
               $"dropMs={_lastDropMs:0.0}";
    }

    /// <summary>QA: which rows still have a visible container (a drop that never restores the
    /// lifted row leaves it collapsed, i.e. the song disappears from the list).</summary>
    internal string DebugRowVisibility()
    {
        int visible = 0;
        var bad = new List<string>();
        for (int i = 0; i < _view.Count; i++)
        {
            if (lstSongs.ItemContainerGenerator.ContainerFromItem(_view[i]) is ListBoxItem item)
            {
                if (item.Visibility == Visibility.Visible) visible++;
                else bad.Add($"{i}={_view[i].DisplayTitle}({item.Visibility})");
            }
            else
            {
                bad.Add($"{i}={_view[i].DisplayTitle}(no-container)");
            }
        }
        return $"rows={_view.Count} visible={visible} srcItem={(_sourceItem == null ? "null" : "set")} bad=[{string.Join(";", bad)}]";
    }

    /// <summary>QA: frame timing of the landing animation, so "is it rendering or is it the code"
    /// can be answered with numbers instead of a feeling.</summary>
    private readonly System.Diagnostics.Stopwatch _frameClock = System.Diagnostics.Stopwatch.StartNew();
    private double _lastFrameMs;
    private double _worstFrameMs;
    private int _frameCount;
    private bool _frameMonitor;
    private readonly List<double> _frameDeltas = new();
    private double _monitorStartMs;
    private double _monitorEndMs;

    internal void StartFrameMonitor(int ms)
    {
        _frameMonitor = true;
        _frameCount = 0;
        _worstFrameMs = 0;
        _frameDeltas.Clear();
        _monitorStartMs = _frameClock.Elapsed.TotalMilliseconds;
        _monitorEndMs = 0;
        _lastFrameMs = _monitorStartMs;
        var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(ms) };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            _monitorEndMs = _frameClock.Elapsed.TotalMilliseconds;
            _frameMonitor = false;
        };
        timer.Start();
    }

    private void OnFrameTick(object? sender, EventArgs e)
    {
        UpdateMainProgress();
        if (!_frameMonitor) return;
        double now = _frameClock.Elapsed.TotalMilliseconds;
        double delta = now - _lastFrameMs;
        _lastFrameMs = now;
        if (delta <= 0 || delta > 400) return;      // pause/gap, not a rendered frame
        _frameCount++;
        _frameDeltas.Add(delta);
        if (delta > _worstFrameMs) _worstFrameMs = delta;
    }

    internal string DebugFrameStats()
    {
        double end = _monitorEndMs > 0 ? _monitorEndMs : _frameClock.Elapsed.TotalMilliseconds;
        double span = Math.Max(1, end - _monitorStartMs);
        double fps = _frameCount * 1000.0 / span;
        double avg = _frameDeltas.Count > 0 ? _frameDeltas.Average() : 0;
        int over20 = 0, over33 = 0, over6 = 0, over9 = 0;
        foreach (var d in _frameDeltas)
        {
            if (d > 20) over20++;
            if (d > 33) over33++;
            if (d > 6.2) over6++;
            if (d > 9) over9++;
        }
        return $"fps={fps:0} frames={_frameCount} avgMs={avg:0.0} worstMs={_worstFrameMs:0.0} " +
               $"over6={over6} over9={over9} over20={over20} over33={over33}";
    }

    private System.Windows.Media.Animation.DoubleAnimation? _animationProbe;

    /// <summary>
    /// QA: play a 2 s full-window opacity Storyboard so the WPF animation clock can be measured on
    /// the actual UI tree. This is the path every Storyboard transition (page/config/drag) uses;
    /// it is not a DispatcherTimer animation.
    /// </summary>
    internal void DebugStartAnimationProbe()
    {
        _animationProbe = new System.Windows.Media.Animation.DoubleAnimation(0.86, 1.0,
            TimeSpan.FromMilliseconds(520))
        {
            AutoReverse = true,
            RepeatBehavior = System.Windows.Media.Animation.RepeatBehavior.Forever,
        };
        rootGrid.BeginAnimation(OpacityProperty, _animationProbe);
    }

    internal void DebugStopAnimationProbe()
    {
        rootGrid.BeginAnimation(OpacityProperty, null);
        rootGrid.Opacity = 1;
        _animationProbe = null;
    }

    internal void DebugStopFrameMonitor()
    {
        if (_frameMonitor) _monitorEndMs = _frameClock.Elapsed.TotalMilliseconds;
        _frameMonitor = false;
    }

    internal string DebugAnimationProbeInfo()
    {
        var meta = System.Windows.Media.Animation.Timeline.DesiredFrameRateProperty.GetMetadata(
            typeof(System.Windows.Media.Animation.Timeline));
        return $"refresh={CurrentLyrics.NativeMethods.DisplayRefreshHz()}Hz " +
               $"timelineDesiredFrameRate={Convert.ToString(meta.DefaultValue) ?? "null"} " +
               $"glass={_glassMode}";
    }

    /// <summary>QA: opens the desktop-lyrics settings window so its sliders can be timed.</summary>
    internal void DebugOpenDesktopSettings() => OpenSettings();

    internal SettingsWindow? DebugSettingsWindow => _settingsWindow;

    private string? _themeImagePath;
}
