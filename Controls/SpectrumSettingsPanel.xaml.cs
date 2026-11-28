using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using CurrentLyrics.Services;

namespace CurrentLyrics.Controls;

/// <summary>
/// 频谱参数面板（就是原来「频谱设置」窗口里那一整摞卡片）。抽出来是为了让
/// **全局设置页**和**单曲设置页**用的是同一个控件——用户要求"设置内容和现在的频谱设置完全一样"，
/// 复制一份 XAML 迟早会走样。
///
/// 用法：构造一次 → <see cref="Bind"/> 指定要编辑哪一份 <see cref="SpectrumSettings"/>。
/// 拖滑块立刻回调 <see cref="Changed"/>（由宿主决定怎么生效、什么时候写盘），**控件自己不写任何文件**。
/// </summary>
public partial class SpectrumSettingsPanel : UserControl
{
    private sealed class SliderBinding
    {
        public DragOnlySlider Slider = null!;
        public Func<double> Read = null!;
        public TextBlock Label = null!;
        public string Unit = "";
        public string Format = "0";
        public Func<double, string>? Text;
    }

    private readonly List<SliderBinding> _sliders = new();
    private readonly List<(CheckBox Box, Func<bool> Read)> _switches = new();
    private bool _loading = true;
    private bool _syncingCover;
    private DispatcherTimer? _coverWatch;

    /// <summary>正在编辑的那一份。全局页是 <see cref="SpectrumOptions.Global"/>，单曲页是那首歌的快照。</summary>
    public SpectrumSettings Target { get; private set; } = new();

    /// <summary>任意一项被改动后触发；参数 <c>placement</c> 表示"动了面板透出，需要重排窗口配色"。</summary>
    public Action<bool>? Changed;

    public SpectrumSettingsPanel()
    {
        InitializeComponent();
        Wire();
        _loading = false;
        Loaded += (_, _) => RefreshCoverTintAvailability();
        Unloaded += (_, _) => _coverWatch?.Stop();
    }

    /// <summary>启用频谱这一行：全局页要，单曲页不要（那边有自己的开关卡片）。</summary>
    public bool ShowEnableRow
    {
        get => rowEnabled.Visibility == Visibility.Visible;
        set => rowEnabled.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>面板透出这一行：只有全局页有（它改的是整个窗口面板的透明度，不按歌变）。</summary>
    public bool ShowPlacementRow
    {
        get => rowSeeThrough.Visibility == Visibility.Visible;
        set => rowSeeThrough.Visibility = value ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>把面板接到某一份参数上，并按它的值把滑块/开关/色板重画一遍。</summary>
    public void Bind(SpectrumSettings target, bool showEnableRow, bool showPlacementRow)
    {
        Target = target ?? new SpectrumSettings();
        ShowEnableRow = showEnableRow;
        ShowPlacementRow = showPlacementRow;

        _loading = true;
        foreach (var binding in _sliders) RefreshSlider(binding);
        foreach (var (box, read) in _switches)
        {
            bool value = read();
            if (box.IsChecked != value) box.IsChecked = value;
        }
        txtColor.Text = Target.Color;
        RebuildSwatches();
        ClosePicker();
        _loading = false;
        RefreshCoverTintAvailability();
        if (_coverWatch == null)
        {
            _coverWatch = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(800) };
            _coverWatch.Tick += (_, _) => RefreshCoverTintAvailability();
        }
        _coverWatch.Start();
    }

    private void Wire()
    {
        Hook(sldHeight, 8, 600, () => Target.Height, v => Target.Height = v, txtHeight, " px");
        Hook(sldBars, 4, 128, () => Target.Bars, v => Target.Bars = (int)Math.Round(v), txtBars, " 条");
        Hook(sldGap, 0, 24, () => Target.Gap, v => Target.Gap = v, txtGap, " px", "0.#");
        Hook(sldRadius, 0, 12, () => Target.CornerRadius, v => Target.CornerRadius = v, txtRadius, " px", "0.#");
        Hook(sldOpacity, 0.05, 1, () => Target.Opacity, v => Target.Opacity = v, txtOpacity, "",
            "0.00", v => $"{v * 100:0}%");
        Hook(sldSeeThrough, 0, 80, () => Target.PanelSeeThrough, v => Target.PanelSeeThrough = (int)Math.Round(v),
            txtSeeThrough, " %", "0", null, placement: true);
        // 颜色暗度：只压频谱自己的颜色（背景由界面外观的「背景暗度」管，两者无关）。
        Hook(sldDarkness, 0, 100, () => Target.Darkness, v => Target.Darkness = v,
            txtDarkness, " %", "0");
        Hook(sldFreqMin, 20, 2000, () => Target.FreqMin, v => Target.FreqMin = v, txtFreqMin, " Hz");
        Hook(sldFreqMax, 1000, 16000, () => Target.FreqMax, v => Target.FreqMax = v, txtFreqMax, " Hz");
        Hook(sldBoost, 1.0, 1.6, () => Target.BoostPerBar, v => Target.BoostPerBar = v, txtBoost, "×", "0.00",
            v => $"{v:0.00}× ≈ +{Math.Clamp((v - 1) * 40, 0, 24):0.0} dB");
        Hook(sldFloor, -90, 0, () => Target.FloorDb, v => Target.FloorDb = v, txtFloor, " dB");
        Hook(sldSpan, 4, 60, () => Target.SpanDb, v => Target.SpanDb = v, txtSpan, " dB");
        Hook(sldFast, 20, 800, () => Target.FastMs, v => Target.FastMs = v, txtFast, " ms");
        Hook(sldSlow, 100, 2400, () => Target.SlowMs, v => Target.SlowMs = v, txtSlow, " ms");
        Hook(sldGhostAlpha, 0, 255, () => Target.GhostAlpha, v => Target.GhostAlpha = (int)Math.Round(v),
            txtGhostAlpha, "");
        Hook(sldPeakThickness, 1, 16, () => Target.PeakThickness, v => Target.PeakThickness = v,
            txtPeakThickness, " px", "0.#");
        Hook(sldSteps, 0, 40, () => Target.Steps, v => Target.Steps = (int)Math.Round(v), txtSteps, "", "0",
            v => v < 2 ? "平滑" : $"{v:0} 段");

        BindSwitch(chkEnabled, () => Target.Enabled, v => Target.Enabled = v);
        BindSwitch(chkAutoGain, () => Target.AutoGain, v => Target.AutoGain = v);
        BindSwitch(chkMirror, () => Target.Mirror, v => Target.Mirror = v);
        BindSwitch(chkGhost, () => Target.Ghost, v => Target.Ghost = v);
        BindSwitch(chkPeak, () => Target.Peak, v => Target.Peak = v);

        // 封面取色：强度 + 深度滑块 + 「当前歌有没有封面」的可用性。
        Hook(sldCoverTint, 0, 1, () => Target.CoverTintStrength, v => Target.CoverTintStrength = v,
            txtCoverTint, "", "0.00", v => $"{v * 100:0}%");
        Hook(sldCoverDepth, 0, 1, () => Target.CoverTintDepth, v => Target.CoverTintDepth = v,
            txtCoverDepth, "", "0.00",
            v => v < 0.25 ? $"偏亮 {v * 100:0}%" : v < 0.65 ? $"适中 {v * 100:0}%" : $"很深 {v * 100:0}%");
        Hook(sldCoverVivid, 0, 1, () => Target.CoverTintVivid, v =>
            {
                Target.CoverTintVivid = v;
                CoverTintState.Invalidate();          // 偏好变了要重新取色
            },
            txtCoverVivid, "", "0.00",
            v => v < 0.2 ? $"占比优先 {v * 100:0}%" : v < 0.7 ? $"均衡 {v * 100:0}%" : $"鲜艳优先 {v * 100:0}%");
        BindSwitch(chkCoverTint, () => Target.CoverTint, v => Target.CoverTint = v);
        chkCoverTint.Click += (_, _) =>
        {
            // 开关只是"想不想用"，真正生效还要当前歌有封面。
            if (_loading || _syncingCover) return;
            RefreshCoverTintAvailability();
        };
    }

    /// <summary>
    /// 「用封面颜色」能不能用：只有当前歌曲**自己有封面**时可用。没有封面时开关显示为关闭且点不动，
    /// 但用户原本的选择不会被改写 —— 换到有封面的歌就恢复。
    /// </summary>
    private void RefreshCoverTintAvailability()
    {
        bool available = CoverTintState.Available;
        _syncingCover = true;
        chkCoverTint.IsEnabled = available;
        bool showOn = Target.CoverTint && available;
        if (chkCoverTint.IsChecked != showOn) chkCoverTint.IsChecked = showOn;
        _syncingCover = false;

        coverTintPanel.IsEnabled = available && Target.CoverTint;
        coverTintPanel.Opacity = coverTintPanel.IsEnabled ? 1.0 : 0.45;
        txtCoverTintHint.Text = available
            ? "取当前歌曲封面里占比较大的颜色，和上面的颜色按强度混合；切歌会平滑过渡。"
            : "当前歌曲没有自己的封面，这一项暂时不可用（不会去采样背景图或歌单封面）。";
    }

    /// <summary>滑块 → 字段。范围、初值、读数文字一起带上。</summary>
    private void Hook(DragOnlySlider slider, double min, double max, Func<double> read, Action<double> write,
        TextBlock label, string unit = "", string format = "0", Func<double, string>? text = null,
        bool placement = false)
    {
        var binding = new SliderBinding
        {
            Slider = slider, Read = read, Label = label, Unit = unit, Format = format, Text = text,
        };
        _sliders.Add(binding);
        slider.Minimum = min;
        slider.Maximum = max;
        slider.IsMoveToPointEnabled = true;
        RefreshSlider(binding);
        slider.ValueChanged += (_, e) =>
        {
            if (_loading) return;
            write(e.NewValue);
            RefreshSliderText(binding);
            Apply(placement);
        };
    }

    private void RefreshSlider(SliderBinding binding)
    {
        var slider = binding.Slider;
        slider.Value = Math.Clamp(binding.Read(), slider.Minimum, slider.Maximum);
        RefreshSliderText(binding);
    }

    private void RefreshSliderText(SliderBinding binding)
    {
        var value = binding.Read();
        binding.Label.Text = binding.Text?.Invoke(value) ?? value.ToString(binding.Format) + binding.Unit;
    }

    private void BindSwitch(CheckBox box, Func<bool> read, Action<bool> write, bool placement = false)
    {
        _switches.Add((box, read));
        box.IsChecked = read();
        box.Click += (_, _) =>
        {
            if (_loading) return;
            write(box.IsChecked == true);
            Apply(placement);
        };
    }

    private void Apply(bool placement) => Changed?.Invoke(placement);

    private void ClosePicker()
    {
        pickerCard.Visibility = Visibility.Collapsed;
        pickerHost.Content = null;
    }

    private void OnSwatchClick(object sender, MouseButtonEventArgs e)
    {
        if (_loading) return;
        if (sender is FrameworkElement element && element.Tag is string hex)
        {
            Target.Color = "#" + SpectrumSettings.NormalizeHex(hex);
            txtColor.Text = Target.Color;
            RememberColor(hex);
            Apply(placement: false);
        }
    }

    /// <summary>点「自选颜色…」展开色盘。拖动实时改色，按确定才记进"最近用过"。</summary>
    private void OnPickColorClick(object sender, RoutedEventArgs e)
    {
        if (pickerCard.Visibility == Visibility.Visible)
        {
            ClosePicker();
            return;
        }

        var panel = new ColorPickerPanel(Target.Color);
        panel.ColorChanged += hex =>
        {
            var clean = SpectrumSettings.NormalizeHex(hex);
            if (clean.Length != 6) return;
            Target.Color = "#" + clean;
            txtColor.Text = Target.Color;
            Apply(placement: false);
        };
        panel.Committed += hex =>
        {
            var clean = SpectrumSettings.NormalizeHex(hex);
            if (clean.Length == 6)
            {
                Target.Color = "#" + clean;
                txtColor.Text = Target.Color;
                RememberColor(clean);
                Apply(placement: false);
            }
            ClosePicker();
        };
        panel.Cancelled += ClosePicker;
        pickerHost.Content = panel;
        pickerCard.Visibility = Visibility.Visible;
        // 色盘在下面，展开后滚到它那里，不然点完像没反应。
        pickerCard.BringIntoView();
    }

    /// <summary>
    /// 把颜色记到"最近用过"最前面，最多留 8 个。**存在全局那份里**：
    /// 调色板是公共的，不按歌分（不然每首歌都要重新攒）。
    /// </summary>
    private void RememberColor(string hex)
    {
        var clean = SpectrumSettings.NormalizeHex(hex);
        if (clean.Length != 6) return;
        var palette = SpectrumOptions.Global.RecentColors ??= new List<string>();
        palette.RemoveAll(h => string.Equals(h, clean, StringComparison.OrdinalIgnoreCase));
        palette.Insert(0, clean);
        while (palette.Count > 8) palette.RemoveAt(palette.Count - 1);
        RebuildSwatches();
    }

    private void RebuildSwatches()
    {
        if (swatchHost == null) return;
        swatchHost.Children.Clear();
        var active = SpectrumSettings.NormalizeHex(Target.Color);
        foreach (var hex in SpectrumOptions.Global.RecentColors ?? new List<string>())
        {
            var swatch = new Border
            {
                Width = 34,
                Height = 24,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(0, 0, 8, 8),
                Cursor = Cursors.Hand,
                Background = new SolidColorBrush(ParseHex(hex)),
                Tag = "#" + hex,
                ToolTip = "#" + hex,
                BorderThickness = new Thickness(
                    string.Equals(hex, active, StringComparison.OrdinalIgnoreCase) ? 2 : 0),
                BorderBrush = Brushes.White,
            };
            swatch.MouseLeftButtonUp += OnSwatchClick;
            swatchHost.Children.Add(swatch);
        }
    }

    private static Color ParseHex(string hex)
    {
        if (hex != null && hex.Length == 6 &&
            byte.TryParse(hex.AsSpan(0, 2), NumberStyles.HexNumber, null, out var r) &&
            byte.TryParse(hex.AsSpan(2, 2), NumberStyles.HexNumber, null, out var g) &&
            byte.TryParse(hex.AsSpan(4, 2), NumberStyles.HexNumber, null, out var b))
            return Color.FromRgb(r, g, b);
        return Color.FromRgb(0xC7, 0x7D, 0xFF);
    }

    // ---------- QA ----------

    internal string DebugSetHeight(double value)
    {
        _loading = false;
        sldHeight.Value = value;
        return $"requested={value:0} applied={Target.Height:0}";
    }

    internal string DebugSetDarkness(double value)
    {
        _loading = false;
        sldDarkness.Value = value;
        var color = Target.ResolveColor();
        return $"slider={sldDarkness.Value:0} setting={Target.Darkness:0} color=#{color.R:X2}{color.G:X2}{color.B:X2}";
    }

    internal string DebugSetSeeThrough(int value)
    {
        _loading = false;
        sldSeeThrough.Value = value;
        return $"see={Target.PanelSeeThrough}";
    }

    internal string DebugState() =>
        $"layer={Target.Layer} bars={Target.Bars} height={Target.Height:0} mirror={Target.Mirror} " +
        $"autoGain={Target.AutoGain} color={Target.Color}";

    internal string DebugPickColor(string hex)
    {
        RememberColor(hex);
        var clean = SpectrumSettings.NormalizeHex(hex);
        if (clean.Length == 6) Target.Color = "#" + clean;
        txtColor.Text = Target.Color;
        Apply(placement: false);
        return $"color={Target.Color} recents={string.Join("/", SpectrumOptions.Global.RecentColors ?? new List<string>())}";
    }

    internal string DebugOpenPicker()
    {
        OnPickColorClick(this, new RoutedEventArgs());
        return pickerCard.Visibility.ToString();
    }

    internal string DebugShowColorCard()
    {
        colorCard.BringIntoView();
        return $"coverTint={Target.CoverTint} strength={Target.CoverTintStrength:0.00} " +
               $"available={CoverTintState.Available} switchEnabled={chkCoverTint.IsEnabled} " +
               $"switchOn={chkCoverTint.IsChecked} sliderEnabled={coverTintPanel.IsEnabled}";
    }
}
