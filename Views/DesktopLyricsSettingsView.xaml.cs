using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using CurrentLyrics.Services;

namespace CurrentLyrics.Views;

public partial class DesktopLyricsSettingsView : UserControl
{
    /// <summary>Close/back requested by the page's own 完成 button.</summary>
    public event Action? CloseRequested;

    private readonly AppSettings _settings;
    private readonly Action<AppSettings> _onApply;
    private bool _initializing = true;

    private readonly PlayerController? _player;
    private System.Windows.Threading.DispatcherTimer? _songTimer;

    public DesktopLyricsSettingsView(AppSettings settings, Action<AppSettings> onApply, PlayerController? player = null)
    {
        InitializeComponent();
        _settings = settings;
        _onApply = onApply;
        _player = player;
        LoadFromSettings();
        _initializing = false;
        RefreshSongOffset();
        _songTimer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromMilliseconds(700) };
        _songTimer.Tick += (_, _) => RefreshSongOffset();
        _songTimer.Start();
        Unloaded += (_, _) => _songTimer?.Stop();

        chkEnable.Checked += (_, _) => Apply(s => s.Enabled = true);
        chkEnable.Unchecked += (_, _) => Apply(s => s.Enabled = false);
        chkTranslation.Checked += (_, _) => Apply(s => s.Translation = true);
        chkTranslation.Unchecked += (_, _) => Apply(s => s.Translation = false);
        chkGlow.Checked += (_, _) => Apply(s => s.GlowEnabled = true);
        chkGlow.Unchecked += (_, _) => Apply(s => s.GlowEnabled = false);
        chkLocked.Checked += (_, _) => Apply(s => s.Locked = true);
        chkLocked.Unchecked += (_, _) => Apply(s => s.Locked = false);
        chkAboveApps.Checked += (_, _) => { if (!_syncingUi) Apply(s => s.OverlayAboveApps = true); };
        chkAboveApps.Unchecked += (_, _) => { if (!_syncingUi) Apply(s => s.OverlayAboveApps = false); };
        sldTilt.ValueChanged += (_, _) =>
        {
            lblTilt.Text = $"{sldTilt.Value:0}°";
            Apply(s => s.TiltAngle = sldTilt.Value);
        };
        sldVp.ValueChanged += (_, _) =>
        {
            lblVp.Text = $"{sldVp.Value:0.0}× 列宽";
            Apply(s => s.VanishingOffset = sldVp.Value);
        };
        sldLines.ValueChanged += (_, _) =>
        {
            lblLines.Text = $"{sldLines.Value:0}";
            Apply(s => s.VisibleLines = (int)sldLines.Value);
        };
        sldScale.ValueChanged += (_, _) =>
        {
            lblScale.Text = $"{sldScale.Value:0.00}×";
            Apply(s => s.CurrentScale = sldScale.Value);
        };
        chkPerspective.Checked += (_, _) => Apply(s => s.Perspective = true);
        chkPerspective.Unchecked += (_, _) => Apply(s => s.Perspective = false);
        // 透视方向镜像：桌面歌词和播放页共用这一个开关（同一个 LyricMirror 属性）。
        chkMirror.Checked += (_, _) => Apply(s => s.LyricMirror = true);
        chkMirror.Unchecked += (_, _) => Apply(s => s.LyricMirror = false);
        rbWenkai.Checked += (_, _) => Apply(s => s.FontFamily = FontResolver.WenKai);
        rbSystem.Checked += (_, _) => Apply(s => s.FontFamily = "Microsoft YaHei UI");

        sldFont.ValueChanged += (_, e) => Apply(s => s.FontSize = Math.Round(e.NewValue));
        sldWidth.ValueChanged += (_, e) => Apply(s => s.LineWidth = Math.Round(e.NewValue / 10) * 10);
        sldGap.ValueChanged += (_, e) => Apply(s => s.LineGap = Math.Round(e.NewValue));
        sldOpacity.ValueChanged += (_, e) => Apply(s => s.Opacity = Math.Round(e.NewValue) / 100.0);
        sldGlowStrength.ValueChanged += (_, e) => Apply(s => s.GlowStrength = Math.Round(e.NewValue) / 100.0);
        sldGlowSpread.ValueChanged += (_, e) => Apply(s => s.GlowSpread = Math.Round(e.NewValue) / 100.0);
        sldAnchor.ValueChanged += (_, e) => Apply(s => { s.Anchor = Math.Round(e.NewValue) / 100.0; s.CustomPosition = false; });
        sldOffset.ValueChanged += (_, e) => Apply(s => s.OffsetMs = (long)(Math.Round(e.NewValue / 100) * 100));


    }

    private void LoadFromSettings()
    {
        chkEnable.IsChecked = _settings.Enabled;
        chkTranslation.IsChecked = _settings.Translation;
        chkGlow.IsChecked = _settings.GlowEnabled;
        chkLocked.IsChecked = _settings.Locked;
        chkAboveApps.IsChecked = _settings.OverlayAboveApps;
        chkPerspective.IsChecked = _settings.Perspective;
        chkMirror.IsChecked = _settings.LyricMirror;
        sldTilt.Value = _settings.TiltAngle;
        sldVp.Value = _settings.VanishingOffset;
        lblVp.Text = $"{_settings.VanishingOffset:0.0}× 列宽";
        sldLines.Value = _settings.VisibleLines;
        sldScale.Value = _settings.CurrentScale;
        lblTilt.Text = $"{_settings.TiltAngle:0}°";
        lblLines.Text = $"{_settings.VisibleLines}";
        lblScale.Text = $"{_settings.CurrentScale:0.00}×";
        bool wenkai = _settings.FontFamily.Contains("LXGW") || _settings.FontFamily.Contains("霞鹜");
        rbWenkai.IsChecked = wenkai;
        rbSystem.IsChecked = !wenkai;
        sldFont.Value = _settings.DisplayFontSize;
        sldWidth.Value = _settings.LineWidth;
        sldGap.Value = _settings.LineGap;
        sldOpacity.Value = _settings.DisplayOpacity * 100;
        sldGlowStrength.Value = _settings.GlowStrength * 100;
        sldGlowSpread.Value = _settings.GlowSpread * 100;
        sldAnchor.Value = _settings.Anchor * 100;

        sldOffset.Value = _settings.OffsetMs;
        UpdateLabels();
    }

    private void UpdateLabels()
    {
        txtFontValue.Text = $"{_settings.DisplayFontSize:0} px";
        txtWidthValue.Text = $"{_settings.LineWidth:0} px";
        txtGapValue.Text = $"{_settings.LineGap:0} px";
        txtOpacityValue.Text = $"{_settings.DisplayOpacity * 100:0}%";
        txtGlowStrength.Text = $"{_settings.GlowStrength * 100:0}%";
        txtGlowSpread.Text = $"{_settings.GlowSpread * 100:0}%";
        txtAnchorValue.Text = $"{_settings.Anchor * 100:0}%";
        txtOffsetValue.Text = _settings.OffsetMs == 0
            ? "同步"
            : $"{(_settings.OffsetMs > 0 ? "+" : "")}{_settings.OffsetMs} ms";
        txtTextColorHex.Text = $"#{_settings.TextColor}";
        txtGlowColorHex.Text = $"#{_settings.GlowColor}";

        btnTextColor.Background = new SolidColorBrush(DesktopLyricsWindow.ParseColor(_settings.TextColor));
        btnGlowColor.Background = new SolidColorBrush(DesktopLyricsWindow.ParseColor(_settings.GlowColor));
        glowPanel.IsEnabled = _settings.GlowEnabled;
        glowPanel.Opacity = _settings.GlowEnabled ? 1 : 0.45;
        // 桌面歌词只剩透明背景，所以「显示在其他应用上层」永远可用。
        aboveRow.IsEnabled = true;
        aboveRow.Opacity = 1;
        _syncingUi = true;
        chkAboveApps.IsChecked = _settings.OverlayAboveApps;
        _syncingUi = false;
        txtSummary.Text = _settings.Enabled ? "已开启 · 播放音乐后同步显示" : "已关闭，样式与位置会保留";
    }

    /// <summary>Repaints just the two colour swatches after a picker closes.</summary>
    private void RefreshColorFields()
    {
        txtTextColorHex.Text = $"#{_settings.TextColor}";
        txtGlowColorHex.Text = $"#{_settings.GlowColor}";
        btnTextColor.Background = new SolidColorBrush(DesktopLyricsWindow.ParseColor(_settings.TextColor));
        btnGlowColor.Background = new SolidColorBrush(DesktopLyricsWindow.ParseColor(_settings.GlowColor));
    }

    private bool _applyQueued;
    private bool _syncingUi;

    private void Apply(Action<AppSettings> change)
    {
        if (_initializing) return;
        change(_settings);
        var normalized = _settings.Normalized();
        _settings.CopyFrom(normalized);
        UpdateLabels();
        QueueApply();
    }

    /// <summary>
    /// One apply per rendered frame, however many events a drag throws at us. Both the sliders and
    /// the inline colour picker go through here: the colour picker fires on every mouse move, and
    /// each apply used to rebuild the overlay's frosted backdrop (20–45 ms) — which is what made a
    /// colour drag stutter instead of previewing.
    /// </summary>
    private void QueueApply()
    {
        if (_applyQueued) return;
        _applyQueued = true;
        Dispatcher.BeginInvoke(new Action(() =>
        {
            _applyQueued = false;
            _onApply(_settings);
        }), System.Windows.Threading.DispatcherPriority.Render);
    }

    private static void Copy(AppSettings from, AppSettings to)
    {
        to.Enabled = from.Enabled;
        to.Translation = from.Translation;
        to.FontSize = from.FontSize;
        to.Opacity = from.Opacity;
        to.OffsetMs = from.OffsetMs;
        to.Height = from.Height;
        to.LineWidth = from.LineWidth;
        to.LineGap = from.LineGap;
        to.Anchor = from.Anchor;
        to.Backdrop = from.Backdrop;
        to.Perspective = from.Perspective;
        to.LyricMirror = from.LyricMirror;
        to.TiltAngle = from.TiltAngle;
        to.VanishingOffset = from.VanishingOffset;
        to.VisibleLines = from.VisibleLines;
        to.CurrentScale = from.CurrentScale;
        to.GlowEnabled = from.GlowEnabled;
        to.GlowStrength = from.GlowStrength;
        to.GlowSpread = from.GlowSpread;
        to.TextColor = from.TextColor;
        to.GlowColor = from.GlowColor;
        to.Locked = from.Locked;
        to.Topmost = from.Topmost;
        to.OverlayAboveApps = from.OverlayAboveApps;
        to.Scale = from.Scale;
        to.FontFamily = from.FontFamily;
        to.Volume = from.Volume;
        to.MusicFolder = from.MusicFolder;
    }

    // ---------- colour picker ----------

    /// <summary>One inline picker right under the row it belongs to: a colour is never worth a
    /// popup or a second window. Dragging previews live, 确定 commits and writes settings.</summary>
    private void ShowColorPicker(ContentControl host, string current, Action<string> assign)
    {
        if (host.Content is Controls.ColorPickerPanel)
        {
            host.Content = null;
            return;
        }
        string original = current;
        var panel = new Controls.ColorPickerPanel(current);
        panel.ColorChanged += hex => Preview(s => assign(hex));
        panel.Committed += hex =>
        {
            Apply(s => assign(hex));
            host.Content = null;
            RefreshColorFields();
        };
        panel.Cancelled += () =>
        {
            // The preview is live, so 取消 has to put the colour back — otherwise cancelling would
            // leave behind a colour the user explicitly rejected.
            Apply(s => assign(original));
            host.Content = null;
            RefreshColorFields();
        };
        host.Content = panel;
    }

    private void OnPickTextColor(object sender, RoutedEventArgs e)
        => ShowColorPicker(textColorHost, _settings.TextColor, hex => _settings.TextColor = hex);

    /// <summary>QA: opens the inline picker so the no-popup layout can be screenshotted.</summary>
    internal void DebugOpenTextColorPicker()
    {
        OnPickTextColor(this, new RoutedEventArgs());
        textColorHost.BringIntoView();
    }

    private void OnPickGlowColor(object sender, RoutedEventArgs e)
        => ShowColorPicker(glowColorHost, _settings.GlowColor, hex => _settings.GlowColor = hex);

    /// <summary>QA: opens the inline glow-colour picker exactly like clicking its swatch.</summary>
    internal void DebugOpenGlowColorPicker()
    {
        OnPickGlowColor(this, new RoutedEventArgs());
        glowColorHost.BringIntoView();
    }

    /// <summary>QA: exactly what the inline picker fires while a colour is dragged.</summary>
    internal void DebugPreviewGlowColor(string hex) => Preview(s => s.GlowColor = hex);

    /// <summary>QA: the same live path for 文字颜色.</summary>
    internal void DebugPreviewTextColor(string hex) => Preview(s => s.TextColor = hex);

    /// <summary>QA: the 确定 path (commit + repaint the swatches).</summary>
    internal void DebugCommitGlowColor(string hex)
    {
        Apply(s => s.GlowColor = hex);
        RefreshColorFields();
    }

    /// <summary>Live recolour without touching the settings file; used while a colour is dragged.</summary>
    private void Preview(Action<AppSettings> change)
    {
        change(_settings);
        UpdateLabels();
        QueueApply();
    }

    private static System.Windows.Media.Color ParseHex(string hex, System.Windows.Media.Color fallback)
    {
        try
        {
            var text = (hex ?? "").Trim().TrimStart('#');
            if (text.Length == 6)
                return System.Windows.Media.Color.FromRgb(
                    Convert.ToByte(text[..2], 16),
                    Convert.ToByte(text.Substring(2, 2), 16),
                    Convert.ToByte(text.Substring(4, 2), 16));
        }
        catch { }
        return fallback;
    }

    private void OnSongOffsetLater(object sender, RoutedEventArgs e) => NudgeSongOffset(-100);
    private void OnSongOffsetEarlier(object sender, RoutedEventArgs e) => NudgeSongOffset(100);
    private void OnSongOffsetZero(object sender, RoutedEventArgs e)
    {
        _player?.ResetSongOffset();
        RefreshSongOffset();
    }

    private void NudgeSongOffset(int delta)
    {
        _player?.NudgeSongOffset(delta);
        RefreshSongOffset();
    }

    /// <summary>Shows the playing song and its own offset, refreshed while the window is open.</summary>
    private void RefreshSongOffset()
    {
        if (_player == null)
        {
            txtSongName.Text = "未在播放";
            txtSongOffset.Text = "0 ms";
            return;
        }
        var song = _player.Current;
        txtSongName.Text = song == null ? "未在播放" : $"{song.DisplayTitle} · {song.DisplayArtist}";
        long value = _player.CurrentSongOffset;
        txtSongOffset.Text = value == 0 ? "0 ms" : $"{value / 100.0:0.0}00 ms".Replace("0.000", "0.0");
        txtSongOffset.Text = $"{value} ms";
    }

    private void OnOffsetLater(object sender, RoutedEventArgs e) => NudgeOffset(-100);
    private void OnOffsetEarlier(object sender, RoutedEventArgs e) => NudgeOffset(100);
    private void OnOffsetZero(object sender, RoutedEventArgs e) => Apply(s => s.OffsetMs = 0);

    private void NudgeOffset(int delta)
    {
        Apply(s => s.OffsetMs = Math.Clamp(s.OffsetMs + delta, -60_000, 60_000));
        sldOffset.Value = _settings.OffsetMs;
    }

    private void OnReset(object sender, RoutedEventArgs e)
    {
        var defaults = new AppSettings();
        Copy(defaults, _settings);
        _initializing = true;
        LoadFromSettings();
        _initializing = false;
        _onApply(_settings);
    }

    private void OnDone(object sender, RoutedEventArgs e) => CloseRequested?.Invoke();
}
