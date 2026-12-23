using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;
using CurrentLyrics.Services;

namespace CurrentLyrics.Views;

/// <summary>
/// 界面外观: the paper colour, the backdrop (a photo or the playing track's cover), its opacity and
/// frosting. Recycled for both the legacy standalone window and the right-side config page.
/// </summary>
public partial class AppearanceSettingsView : UserControl
{
    private static readonly string[] SurfacePresets =
    {
        "FFFFFF", "E8EEF8", "F4EFE6", "E7F2EE", "F6EDF2", "EEF0F4",
        "0B0E14", "101725", "0A1512", "171021",
    };

    private static readonly string[] SurfaceNames =
    {
        "白", "雾蓝", "米白", "淡青", "藕粉", "浅灰",
        "墨黑", "夜蓝", "深墨绿", "深紫",
    };

    private readonly AppSettings _settings;
    private readonly Action<AppSettings> _onApply;
    private readonly Action? _onPreview;
    private readonly Action? _onBackdrop;
    private bool _initializing = true;

    /// <summary>Close/back requested by the page host (used by the optional page-only 完成 button).</summary>
    public event Action? CloseRequested;

    /// <summary>True while the app is restarting after a GlassUi / transparent-window mode change.</summary>
    internal static bool DebugNoRestart;
    private bool _restarting;
    private DispatcherTimer? _chromeRestartTimer;
    private string? _pendingChromeRestartMessage;

    public AppearanceSettingsView(AppSettings settings, Action<AppSettings> onApply, Action? onPreview = null,
        Action? onBackdrop = null)
    {
        InitializeComponent();
        _settings = settings;
        _onApply = onApply;
        _onPreview = onPreview ?? (() => onApply(settings));
        _onBackdrop = onBackdrop;

        RebuildSurfacePresets();

        sldSurfaceOpacity.ValueChanged += (_, e) =>
        {
            if (_initializing) return;
            txtSurfaceOpacity.Text = $"{e.NewValue:0}%";
            Apply(s => s.SurfaceOpacity = Math.Round(e.NewValue));
            // Layer transparency is decided when the window is created. 100% -> 半透明 needs
            // AllowsTransparency; wait until the user stops dragging, then restart once.
            ScheduleChromeRestart(null);
        };
        sldSurfaceBlur.ValueChanged += (_, e) =>
        {
            if (_initializing) return;
            txtSurfaceBlur.Text = $"{e.NewValue:0} px";
            Apply(s => s.SurfaceBlur = Math.Round(e.NewValue));
        };
        sldThemeOpacity.ValueChanged += (_, e) =>
        {
            if (_initializing) return;
            txtThemeOpacity.Text = $"{e.NewValue:0}%";
            if (_onBackdrop != null)
            {
                // 只改一层 alpha。走 Apply 的话每帧会重跑整套配色（换窗口 Background、换全部画刷）
                // 并写一次盘，分层窗口在拖动时整块屏幕都在闪（用户 1.3.30）。
                _settings.ThemeOpacity = Math.Round(e.NewValue);
                _onBackdrop();
            }
            else Apply(s => s.ThemeOpacity = Math.Round(e.NewValue));
            // 封面不透明度到 0% 时“有封面”就不成立：背景色半透明需要切到分层窗口才能看到桌面；
            // 从 0% 拉回来则切回普通窗口，别让普通使用一直待在软件合成路径里。
            ScheduleChromeRestart(null);
        };
        sldThemeBlur.ValueChanged += (_, e) =>
        {
            if (_initializing) return;
            txtThemeBlur.Text = $"{e.NewValue:0} px";
            Apply(s => s.ThemeBlur = Math.Round(e.NewValue));
        };
        sldThemeScrim.ValueChanged += (_, e) =>
        {
            if (_initializing) return;
            txtThemeScrim.Text = $"{e.NewValue:0}%";
            if (_onBackdrop != null)
            {
                _settings.ThemeScrim = Math.Round(e.NewValue);
                _onBackdrop();
            }
            else Apply(s => s.ThemeScrim = Math.Round(e.NewValue));
        };
        chkMinimizeOnClose.Checked += (_, _) =>
        {
            if (!_initializing) Apply(s => s.MinimizeOnClose = true);
        };
        chkMinimizeOnClose.Unchecked += (_, _) =>
        {
            if (!_initializing) Apply(s => s.MinimizeOnClose = false);
        };
        chkGlassUi.Checked += (_, _) =>
        {
            if (_initializing) return;
            Apply(s => s.GlassUi = true);
            RestartForModeChange("正在重启以应用玻璃界面…");
        };
        chkGlassUi.Unchecked += (_, _) =>
        {
            if (_initializing) return;
            Apply(s => s.GlassUi = false);
            RestartForModeChange("正在重启以回到旧版界面…");
        };

        txtVersion.Text = Services.UpdateService.CurrentVersion;
        txtUpdateFeed.Text = Services.UpdateService.ResolveFeed(_settings.UpdateFeed);
        LoadFromSettings();
        _initializing = false;
        Unloaded += (_, _) => _chromeRestartTimer?.Stop();
    }

    /// <summary>The page host shows its own close affordance; the legacy window keeps its title-bar ×.</summary>
    internal void ShowPageCloseButton() => btnPageDone.Visibility = Visibility.Visible;

    private void OnPageDone(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();

    /// <summary>One colour chip; the chosen one gets a light ring.</summary>
    private Button Swatch(string hex, string name, Action<AppSettings> change)
    {
        var color = Services.Palette.Parse(hex);
        var button = new Button
        {
            Width = 34,
            Height = 26,
            Margin = new Thickness(0, 0, 8, 8),
            Cursor = System.Windows.Input.Cursors.Hand,
            ToolTip = name,
            Background = new SolidColorBrush(color),
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            Style = (Style)Application.Current.Resources["GhostButton"],
        };
        button.Click += (_, _) =>
        {
            Apply(change);
            RefreshFields();
        };
        return button;
    }

    /// <summary>
    /// 「常用背景色」那一排：用户调过的颜色（最近的在前）＋ 剩下的默认色，总数固定等于默认色数量，
    /// 最后永远是「透明」。每调一次色，队首多一个，队尾就少一个默认色。
    /// </summary>
    private void RebuildSurfacePresets()
    {
        surfacePresets.Children.Clear();
        int total = SurfacePresets.Length;
        var customs = (_settings.RecentSurfaceColors ?? new List<string>())
            .Select(h => Services.Palette.Normalize(h, ""))
            .Where(h => h.Length is 6 or 8)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(total)
            .ToList();
        foreach (var hex in customs)
            surfacePresets.Children.Add(Swatch(hex, "#" + hex, s => s.ThemeSurface = hex));
        for (int i = 0; i < total - customs.Count; i++)
        {
            var hex = SurfacePresets[i];
            surfacePresets.Children.Add(Swatch(hex, SurfaceNames[i], s => s.ThemeSurface = hex));
        }
        // 透明：面板不再铺自己的底色，封面/背景图整面透出来。存成 8 位 AARRGGBB（"00RRGGBB"），
        // 颜色本身留着给文字和强调色算对比度。
        surfacePresets.Children.Add(TransparentSwatch());
    }

    /// <summary>刚调好的颜色记进常用色：同一颜色只留一份并提到最前，超过默认色数量就丢掉最旧的。</summary>
    private void RememberSurface(string hex)
    {
        var normalized = Services.Palette.Normalize(hex, "");
        if (normalized.Length == 0) return;
        var list = _settings.RecentSurfaceColors ??= new List<string>();
        list.RemoveAll(h => string.Equals(h, normalized, StringComparison.OrdinalIgnoreCase));
        list.Insert(0, normalized);
        int max = SurfacePresets.Length;
        if (list.Count > max) list.RemoveRange(max, list.Count - max);
        SettingsStore.Save(_settings);
        RebuildSurfacePresets();
    }

    /// <summary>一次「调完色」的完整动作：落设置、记常用色、刷新这一排和色块。</summary>
    private void CommitSurfaceColor(string hex)
    {
        Apply(s => s.ThemeSurface = hex);
        RememberSurface(hex);
        RefreshFields();
        RestartIfChromeChanged();
    }

    /// <summary>当前配置是否真的需要分层窗口（见 <see cref="Services.WindowChromePolicy"/>）。</summary>
    private bool WantsLayeredBackground =>
        Services.WindowChromePolicy.NeedsLayeredWindow(_settings);

    /// <summary>The main window, whether this view is inside the old window wrapper or the new page host.</summary>
    private MainWindow? OwnerMain
    {
        get
        {
            var host = Window.GetWindow(this);
            return host as MainWindow ?? host?.Owner as MainWindow;
        }
    }

    /// <summary>当前这个窗口是不是分层（透明背景）窗口。</summary>
    private bool WindowIsGlass => OwnerMain?.DebugGlassMode ?? false;

    /// <summary>
    /// 透明背景要求窗口是分层窗口（AllowsTransparency + 无边框），而这只能在窗口创建前决定。
    /// 现在两个方向都切换：需要桌面透出时切分层，有封面/背景变实时不透明时切回普通窗口，避免
    /// 一直留在较慢的软件合成路径里。
    /// </summary>
    private void RestartIfChromeChanged(string? message = null)
    {
        if (_settings.GlassUi) return;
        bool wantsLayered = WantsLayeredBackground;
        if (wantsLayered == WindowIsGlass) return;
        RestartProcess(message ?? (wantsLayered
            ? "正在重启以应用半透明背景…"
            : "正在重启以恢复普通窗口…"));
    }

    /// <summary>滑块拖动结束约 0.7 秒后，只在当前窗口形态确实需要切换时重启一次。</summary>
    private void ScheduleChromeRestart(string? message)
    {
        _pendingChromeRestartMessage = message;
        if (_chromeRestartTimer == null)
        {
            _chromeRestartTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
            _chromeRestartTimer.Tick += (_, _) =>
            {
                _chromeRestartTimer?.Stop();
                RestartIfChromeChanged(_pendingChromeRestartMessage);
            };
        }
        _chromeRestartTimer.Stop();
        _chromeRestartTimer.Start();
    }

    /// <summary>玻璃 UI 开关切换后需要重启，让主窗口按新模式创建。</summary>
    private void RestartForModeChange(string message)
    {
        RestartProcess(message);
    }

    private void RestartProcess(string message)
    {
        if (_restarting) return;
        if (DebugNoRestart) return;
        _restarting = true;
        txtSurfaceHint.Text = message;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            bool started = false;
            try
            {
                // 先把单实例让出来，否则新进程会把自己当成第二个副本、只去激活旧窗口。
                Services.SingleInstance.Release();
                var launcher = Services.Layout.LauncherPath;
                var start = System.IO.File.Exists(launcher) ? launcher : Environment.ProcessPath;
                if (!string.IsNullOrEmpty(start))
                    started = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(start)
                    {
                        UseShellExecute = true,
                        WorkingDirectory = Services.Layout.Root,
                    }) != null;
            }
            catch { }
            if (!started)
            {
                // 起不来就别把自己关掉，否则用户面对的是「点了切换，程序没了」。
                txtSurfaceHint.Text = "自动重启失败：请手动关闭后再打开程序。";
                _restarting = false;
                Services.SingleInstance.TryAcquire();
                return;
            }
            if (OwnerMain is MainWindow main) main.ForceExit();
            else Application.Current.Shutdown();
        }), System.Windows.Threading.DispatcherPriority.Background);
    }

    /// <summary>The 透明 chip: keeps the current colour (it still drives the ink and the accent) but
    /// stores it with a zero alpha, which makes every panel paint nothing at all. The checkerboard is
    /// the usual "no colour" pattern — a plain light chip looked like one more white preset.</summary>
    private Button TransparentSwatch()
    {
        var light = Color.FromRgb(0xE9, 0xEB, 0xEF);
        var dark = Color.FromRgb(0xC9, 0xCE, 0xD6);
        var checker = new DrawingBrush
        {
            TileMode = TileMode.Tile,
            Viewport = new Rect(0, 0, 12, 12),
            ViewportUnits = BrushMappingMode.Absolute,
            Stretch = Stretch.None,
            Drawing = new DrawingGroup
            {
                Children =
                {
                    new GeometryDrawing(new SolidColorBrush(light), null, new RectangleGeometry(new Rect(0, 0, 12, 12))),
                    new GeometryDrawing(new SolidColorBrush(dark), null, new RectangleGeometry(new Rect(0, 0, 6, 6))),
                    new GeometryDrawing(new SolidColorBrush(dark), null, new RectangleGeometry(new Rect(6, 6, 6, 6))),
                },
            },
        };
        var button = new Button
        {
            Width = 56,
            Height = 26,
            Margin = new Thickness(0, 0, 8, 8),
            Cursor = System.Windows.Input.Cursors.Hand,
            Background = checker,
            BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0, 0, 0)),
            BorderThickness = new Thickness(1),
            Style = (Style)Application.Current.Resources["GhostButton"],
            Content = new TextBlock
            {
                Text = "透明",
                FontSize = 11,
                Foreground = new SolidColorBrush(Color.FromRgb(0x22, 0x25, 0x2B)),
            },
        };
        button.Click += (_, _) =>
        {
            var rgb = Services.Palette.Normalize(_settings.ThemeSurface, Services.Palette.DefaultSurface);
            if (rgb.Length == 8) rgb = rgb.Substring(2);
            Apply(s => s.ThemeSurface = "00" + rgb);
            RefreshFields();
            RestartIfChromeChanged();
        };
        return button;
    }

    private void LoadFromSettings()
    {
        txtSurfaceOpacity.Text = $"{_settings.SurfaceOpacity:0}%";
        txtSurfaceBlur.Text = $"{_settings.SurfaceBlur:0} px";
        txtThemeOpacity.Text = $"{_settings.ThemeOpacity:0}%";
        txtThemeBlur.Text = $"{_settings.ThemeBlur:0} px";
        txtThemeScrim.Text = $"{_settings.ThemeScrim:0}%";
        sldSurfaceOpacity.Value = Math.Clamp(_settings.SurfaceOpacity, 0, 100);
        sldSurfaceBlur.Value = Math.Clamp(_settings.SurfaceBlur, 0, 60);
        sldThemeOpacity.Value = Math.Clamp(_settings.ThemeOpacity, 0, 100);
        sldThemeBlur.Value = Math.Clamp(_settings.ThemeBlur, 0, 60);
        sldThemeScrim.Value = Math.Clamp(_settings.ThemeScrim, 0, 100);
        chkMinimizeOnClose.IsChecked = _settings.MinimizeOnClose;
        chkGlassUi.IsChecked = _settings.GlassUi;
        RefreshFields();
    }

    private void RefreshFields()
    {
        string surfaceHex = Services.Palette.Normalize(_settings.ThemeSurface, Services.Palette.DefaultSurface);
        txtSurfaceHex.Text = "#" + surfaceHex;
        var preview = Services.Palette.Parse(surfaceHex);
        // A fully transparent surface would make the preview chip invisible; show it faintly instead.
        if (preview.A < 0x30) preview = Color.FromArgb(0x30, preview.R, preview.G, preview.B);
        bdSurface.Background = new SolidColorBrush(preview);

        string image = (_settings.ThemeImage ?? "").Trim();
        bool cover = image.Equals(Services.Palette.CoverToken, StringComparison.OrdinalIgnoreCase);
        bool glassFallback = _settings.GlassUi && image.Length == 0;
        txtThemeImage.Text = cover || glassFallback
            ? (glassFallback ? "当前歌曲封面（玻璃界面）" : "当前歌曲封面")
            : image.Length == 0 ? "未设置" : Path.GetFileName(image);

        // 背景色自己的不透明度 / 磨砂只在背景色启用时有用；没有封面时磨砂也没有东西可磨。
        bool colorEnabled = Services.Palette.SurfaceEnabled(surfaceHex);
        bool hasBackdrop = cover || glassFallback || (image.Length > 0 && File.Exists(image));
        sldSurfaceOpacity.IsEnabled = colorEnabled;
        sldSurfaceOpacity.Opacity = colorEnabled ? 1 : 0.4;
        txtSurfaceOpacity.Opacity = colorEnabled ? 1 : 0.4;
        bool colorBlurUsable = colorEnabled && hasBackdrop;
        sldSurfaceBlur.IsEnabled = colorBlurUsable;
        sldSurfaceBlur.Opacity = colorBlurUsable ? 1 : 0.4;
        txtSurfaceBlur.Opacity = colorBlurUsable ? 1 : 0.4;
        // Opacity and frosting only mean something when something is behind the window.
        sldThemeOpacity.IsEnabled = hasBackdrop;
        sldThemeBlur.IsEnabled = hasBackdrop;
        sldThemeOpacity.Opacity = hasBackdrop ? 1 : 0.4;
        sldThemeBlur.Opacity = hasBackdrop ? 1 : 0.4;
        txtThemeOpacity.Opacity = hasBackdrop ? 1 : 0.4;
        txtThemeBlur.Opacity = hasBackdrop ? 1 : 0.4;
        // 背景暗度跟有没有图无关：它压的是窗口里那一层黑。没有背景图时（尤其是透明背景）
        // 压的是桌面，照样有效。以前跟着 hasBackdrop 一起被禁用，滑块却还是满亮，拖了没反应。
        sldThemeScrim.IsEnabled = true;
        sldThemeScrim.Opacity = 1;
        txtThemeScrim.Opacity = 1;
    }

    /// <summary><paramref name="persist"/> is false while the picker is being dragged: the window
    /// recolours live, but the settings file is only written once the change is committed.</summary>
    private void Apply(Action<AppSettings> change, bool persist = true)
    {
        change(_settings);
        if (!persist)
        {
            _onPreview();
            return;
        }
        SettingsStore.Save(_settings);
        _onApply(_settings);
    }


    private void OnSurfaceSwatchClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        => ShowPickerFor("背景色", _settings.ThemeSurface, "ThemeSurface");

    /// <summary>QA: open the background-colour picker without a synthetic click.</summary>
    internal void DebugShowSurfacePicker()
        => ShowPickerFor("背景色", _settings.ThemeSurface, "ThemeSurface");

    /// <summary>QA：像拖滑块一样改背景暗度，走和用户完全相同的回调链。</summary>
    internal string DebugSetScrim(double value)
    {
        _initializing = false;
        sldThemeScrim.Value = value;
        return $"enabled={sldThemeScrim.IsEnabled} slider={sldThemeScrim.Value:0} setting={_settings.ThemeScrim:0}";
    }

    private void ShowPickerFor(string title, string current, string field)
    {
        pickerTitle.Text = title;
        var panel = new Controls.ColorPickerPanel(current);
        panel.ColorChanged += hex => Apply(s =>
        {
            if (field == "ThemeAccent") s.ThemeAccent = hex;
            else s.ThemeSurface = hex;
        }, persist: false);
        panel.Committed += hex =>
        {
            if (field == "ThemeSurface")
            {
                CommitSurfaceColor(hex);
            }
            else
            {
                Apply(s =>
                {
                    if (field == "ThemeAccent") s.ThemeAccent = hex;
                });
                RefreshFields();
            }
            pickerCard.Visibility = Visibility.Collapsed;
            pickerHost.Content = null;
        };
        panel.Cancelled += () =>
        {
            pickerCard.Visibility = Visibility.Collapsed;
            pickerHost.Content = null;
        };
        pickerHost.Content = panel;
        pickerCard.Visibility = Visibility.Visible;
    }

    private void OnCheckUpdate(object sender, RoutedEventArgs e) => _ = CheckUpdateAsync();

    /// <summary>真正的退出。开了「关闭窗口时最小化」以后标题栏的 ✕ 不再结束进程，这里是备用出口。</summary>
    private void OnQuit(object sender, RoutedEventArgs e) => Application.Current.Shutdown();

    /// <summary>完全离线的更新方式：U 盘/移动硬盘上带着 zip 过来，直接选文件替换，
    /// 不需要任何网络，也不需要更新源地址。</summary>
    private void OnUpdateFromFile(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择更新包",
            Filter = "更新包 (*.zip)|*.zip|所有文件 (*.*)|*.*",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        var name = System.IO.Path.GetFileName(dialog.FileName);
        var answer = MessageBox.Show(Window.GetWindow(this),
            $"用「{name}」替换当前程序并重启？\n\n设置和歌单在 data 文件夹里，会保留。",
            "从文件更新", MessageBoxButton.OKCancel, MessageBoxImage.Question);
        if (answer != MessageBoxResult.OK) return;
        try
        {
            txtUpdateStatus.Text = "正在重启更新…";
            Services.UpdateService.ApplyAndRestart(dialog.FileName);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            txtUpdateStatus.Text = "更新失败：" + ex.GetType().Name;
        }
    }

    private async Task CheckUpdateAsync()
    {
        btnCheckUpdate.IsEnabled = false;
        txtUpdateStatus.Text = "检查中…";
        try
        {
            string feed = (txtUpdateFeed.Text ?? "").Trim();
            if (feed != _settings.UpdateFeed)
            {
                // 只在用户真的改了地址时才落盘；包自带的默认值不写进设置，换包才能生效。
                _settings.UpdateFeed = Services.UpdateService.ResolveFeed("") == feed ? "" : feed;
                SettingsStore.Save(_settings);
            }
            if (feed.Length == 0)
            {
                txtUpdateStatus.Text = "先填更新源（文件夹或 http 地址）";
                return;
            }
            var feeds = Services.UpdateService.ResolveFeeds(_settings.UpdateFeed);
            var (manifest, hit) = await Services.UpdateService.CheckAnyAsync(feeds);
            if (manifest == null)
            {
                txtUpdateStatus.Text = "没找到 latest.json";
                return;
            }
            feed = hit;
            if (!Services.UpdateService.IsNewerThanCurrent(manifest))
            {
                txtUpdateStatus.Text = $"已是最新 {Services.UpdateService.CurrentVersion}";
                return;
            }
            var answer = MessageBox.Show(Window.GetWindow(this),
                $"发现新版本 {manifest.Version}（当前 {Services.UpdateService.CurrentVersion}）\n\n{manifest.Notes}\n\n下载并重启更新？",
                "检查更新", MessageBoxButton.OKCancel, MessageBoxImage.Question);
            if (answer != MessageBoxResult.OK) return;

            if (Services.VersionStore.Enabled)
            {
                var installProgress = new Progress<double>(p => txtUpdateStatus.Text = $"下载中 {p * 100:0}%");
                var installed = await Services.UpdateService.InstallAsync(feed, manifest, installProgress);
                txtUpdateStatus.Text = $"正在重启到 {installed}…";
                var launcher = Services.Layout.LauncherPath;
                if (System.IO.File.Exists(launcher)) System.Diagnostics.Process.Start(launcher);
                Application.Current.Shutdown();
                return;
            }

            var progress = new Progress<double>(p => txtUpdateStatus.Text = $"下载中 {p * 100:0}%");
            var zip = await Services.UpdateService.FetchAsync(feed, manifest, progress);
            txtUpdateStatus.Text = "正在重启更新…";
            Services.UpdateService.ApplyAndRestart(zip);
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            txtUpdateStatus.Text = "更新失败：" + ex.GetType().Name;
        }
        finally
        {
            btnCheckUpdate.IsEnabled = true;
        }
    }

    private void OnUseThemeCover(object sender, RoutedEventArgs e)
    {
        Apply(s => s.ThemeImage = Services.Palette.CoverToken);
        RefreshFields();
        // 有封面后不必再走分层窗口：立即切回 GPU 合成的普通窗口。
        RestartIfChromeChanged();
    }

    private void OnPickThemeImage(object sender, RoutedEventArgs e)
    {
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "选择界面背景图",
            Filter = "图片|*.jpg;*.jpeg;*.png;*.webp;*.bmp",
            CheckFileExists = true,
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        Apply(s => s.ThemeImage = dialog.FileName);
        RefreshFields();
        RestartIfChromeChanged();
    }

    private void OnClearThemeImage(object sender, RoutedEventArgs e)
    {
        Apply(s => s.ThemeImage = "");
        RefreshFields();
        // 没封面后，半透明背景色要透出桌面就只剩分层窗口一条路。
        RestartIfChromeChanged();
    }

    // ---- QA (--swatch-qa) ---------------------------------------------------------------
    /// <summary>Same path as closing the colour picker with 确定.</summary>
    internal void DebugCommitSurface(string hex) => CommitSurfaceColor(hex);

    /// <summary>Same path as clicking the 透明 chip.</summary>
    internal void DebugClickTransparent()
    {
        var rgb = Services.Palette.Normalize(_settings.ThemeSurface, Services.Palette.DefaultSurface);
        if (rgb.Length == 8) rgb = rgb.Substring(2);
        Apply(s => s.ThemeSurface = "00" + rgb);
        RefreshFields();
        RestartIfChromeChanged();
    }

    /// <summary>QA: 这次切换要不要重开窗口（只有「需要分层背景但当前不是分层窗口」才需要）。</summary>
    internal string DebugChromePlan =>
        $"wantsLayered={WantsLayeredBackground} glass={WindowIsGlass} restart={WantsLayeredBackground != WindowIsGlass} " +
        $"surface={_settings.ThemeSurface} surfaceOpacity={_settings.SurfaceOpacity:0} hint='{txtSurfaceHint.Text}'";

    /// <summary>这一排现在长什么样：chip 数量（含透明）、颜色顺序、设置里记的常用色。</summary>
    internal string DebugPresets
    {
        get
        {
            var chips = surfacePresets.Children.OfType<Button>().ToList();
            var colors = chips.Select(b => b.Background is SolidColorBrush brush
                ? $"{brush.Color.R:X2}{brush.Color.G:X2}{brush.Color.B:X2}"
                : "checker").ToList();
            return $"chips={chips.Count} colors=[{string.Join(",", colors)}] " +
                   $"recent=[{string.Join(",", _settings.RecentSurfaceColors ?? new List<string>())}]";
        }
    }
}
