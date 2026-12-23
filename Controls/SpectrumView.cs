using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CurrentLyrics.Services;

namespace CurrentLyrics.Controls;

/// <summary>
/// 镜像频谱条。中间低频、两边高频（<c>Mirror=false</c> 时从左到右由低到高），
/// 实心条 + 慢衰减残影。
///
/// 所有外观参数都来自 <see cref="SpectrumSettings"/>（settings.json 的 <c>Spectrum</c> 节点），
/// 改完重启生效。数据来自 <see cref="SpectrumService"/>（WASAPI 回环），播什么都会跳。
///
/// 所有实例共用一个回环，且**从不 Stop** —— 页面切换时控件会被移出可视树再放回来，
/// 停掉再恢复要重新初始化 WASAPI，中间会丢几秒数据（看起来就是"频谱不动了"）。
/// </summary>
public sealed class SpectrumView : FrameworkElement
{
    private static SpectrumService? _shared;
    private static int _users;
    private static readonly List<SpectrumView> _live = new();

    private readonly SpectrumService _service;
    private SpectrumSettings _options = SpectrumOptions.Current;

    private SolidColorBrush? _fill;
    private SolidColorBrush? _ghost;
    private SolidColorBrush? _peak;
    private Color _cachedFill = Colors.Transparent;
    private double _cachedAlpha = -1;
    private int _cachedGhostAlpha = -1;
    private Color _cachedPeak = Colors.Transparent;
    private double _cachedPeakAlpha = -1;

    /// <summary>
    /// QA 用：把两路柱子数据钉死。没有声音的机器上也能稳定截图、量像素，
    /// 验证"落点"画在哪、"段落"到底量化了几档。只在 --spectrum-peak 里赋值。
    /// </summary>
    internal static float[]? DebugFast;
    internal static float[]? DebugSlow;

    private bool _running;
    private DispatcherTimer? _timer;
    /// <summary>最后收到真正合成帧的时间（Environment.TickCount64 毫秒）。兜底定时器只在
    /// 合成帧真的停住（离屏 QA 等）时才 InvalidateVisual，避免正常窗口里额外多出 30 次/秒的重绘。</summary>
    private long _lastCompositionTick;

    /// <summary>诊断用：回环抓了多少字节、画出来多大、当前最大值。</summary>
    public string DebugState
    {
        get
        {
            var fast = _service.Read();
            float max = 0;
            foreach (var value in fast) if (value > max) max = value;
            return $"running={_service.Running} bytes={_service.BytesCaptured} frames={_service.Frames} " +
                   $"device='{_service.ActiveDevice}' taps=[{_service.TapDiagnostics}] " +
                   $"size={ActualWidth:0}x{ActualHeight:0} visible={IsVisible} bars={fast.Length} max={max:0.00} " +
                   $"vals=[{string.Join(",", fast.Select(v => v.ToString("0.00")))}]";
        }
    }

    public SpectrumView()
    {
        _service = Acquire();
        _options = SpectrumOptions.Current;
        _service.Configure(_options);
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        _live.Add(this);
        Loaded += OnLoaded;
        Unloaded += OnUnloaded;
    }

    /// <summary>
    /// 参数被设置窗口改过之后调这个：服务重新分配缓冲、所有活着的控件马上按新参数重画。
    /// 不用重启 —— 「频谱设置」里拖滑块就是走这条路。
    /// </summary>
    /// <summary>
    /// 这个实例被单独关掉（播放页的「显示频谱」开关）：无论全局频谱参数怎么设，它都不显示。
    /// 注意它只影响这一个控件，不会去动 SpectrumOptions。
    /// </summary>
    public bool Suppressed
    {
        get => _suppressed;
        set
        {
            if (_suppressed == value) return;
            _suppressed = value;
            ApplyOptions();
        }
    }

    private bool _suppressed;

    /// <summary>
    /// 这个实例自己说了算（播放页那一份）：勾了播放页的「显示频谱」就显示，不看全局的「启用频谱」。
    /// 否则两个开关叠在一起，用户勾了播放页那个还是一根柱子都没有（全局那个默认是关的）。
    /// </summary>
    public bool ForceOn { get; set; }

    /// <summary>QA：采集服务到底起没起来。stopped 时柱子必然是 0（只是控件显示了）。</summary>
    internal static string DebugServiceState =>
        _shared == null ? "none" : (_shared.Running ? "running" : "stopped");

    public static void RefreshAll()
    {
        var options = SpectrumOptions.Current;
        _shared?.Configure(options);
        foreach (var view in _live.ToArray())
        {
            view._options = options;
            view.ApplyOptions();
        }
    }

    /// <summary>把高度 / 透明度和开关落到控件上（参数可以在启动之后改）。</summary>
    private void ApplyOptions()
    {
        var options = SpectrumOptions.Current;
        _options = options;
        bool wanted = !Suppressed && (ForceOn || options.Enabled);
        Visibility = wanted ? Visibility.Visible : Visibility.Collapsed;
        if (!wanted) return;
        // 设置窗口里刚勾上「启用频谱」时，服务在启动那次因为 Enabled=false 根本没开始抓音频；
        // 只把控件显示出来，柱子会一直是 0（用户：进设置里打开，居然显示不出来）。Start 是幂等的。
        _service.Start();
        double targetHeight = Math.Max(8, options.Height);
        if (double.IsNaN(Height) || Math.Abs(Height - targetHeight) > 0.5) Height = targetHeight;
        // 频谱现在在背景色之上、UI 之下，不再被背景色盖住；颜色直接用频谱设置里的原色，
        // 不再根据 SurfaceBrush 做"反解"——那种做法正是让它和背景色相融、色相跑掉的原因。
        Opacity = 1;
        InvalidateVisual();
    }

    private static SpectrumService Acquire()
    {
        if (_shared == null)
        {
            _shared = new SpectrumService();
            _shared.Configure(SpectrumOptions.Current);
            _shared.Start();
        }
        _users++;
        return _shared;
    }

    private static void Release()
    {
        // 故意不 Stop，理由见类注释。
        if (_users > 0) _users--;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        _service.Start();   // 幂等：布局重建会被移除又加回来，这里确保回环是活的

        // 高度也交给配置，XAML 那边不写死，否则改了 spectrum.json 没反应。
        ApplyOptions();

        if (_running) return;
        _running = true;
        _lastCompositionTick = 0;
        CompositionTarget.Rendering += OnFrame;
        // Rendering 在正常窗口里每帧都来；QA 的离屏渲染循环不一定驱动它，所以再挂一个定时器兜底。
        // OnFrame 会判断 150ms 内有没有真正的合成帧，有的话定时器直接返回（不再叠加 30Hz 重绘）。
        _timer ??= new DispatcherTimer(DispatcherPriority.Render)
        {
            Interval = TimeSpan.FromMilliseconds(33),
        };
        _timer.Tick -= OnFrame;
        _timer.Tick += OnFrame;
        _timer.Start();
    }

    private void OnUnloaded(object sender, RoutedEventArgs e)
    {
        if (_running)
        {
            CompositionTarget.Rendering -= OnFrame;
            _running = false;
        }
        if (_timer != null)
        {
            _timer.Tick -= OnFrame;
            _timer.Stop();
        }
        Release();
    }

    private void OnFrame(object? sender, EventArgs e)
    {
        if (sender is DispatcherTimer)
        {
            // Normal window: CompositionTarget.Rendering is already updating every compositor frame.
            // The 33 ms timer is only an offscreen/QA fallback and must not cause extra full redraws.
            if (Environment.TickCount64 - _lastCompositionTick < 150) return;
        }
        else
        {
            _lastCompositionTick = Environment.TickCount64;
        }
        if (!IsVisible || ActualWidth < 4 || ActualHeight < 4) return;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext dc)
    {
        double width = ActualWidth;
        double height = ActualHeight;
        if (width <= 1 || height <= 1) return;

        var options = SpectrumOptions.Current;
        _options = options;
        Color color = options.ResolveColor();
        double alpha = Math.Clamp(options.Opacity, 0.02, 1);
        // 直接使用频谱自己的颜色，不按某个"底下颜色"反解。柱子不会被背景色盖住，背景色也不会混进来。
        Color drawn = color;
        if (_fill == null || drawn != _cachedFill || alpha != _cachedAlpha)
        {
            _cachedFill = drawn;
            _cachedAlpha = alpha;
            _fill = Freeze(Color.FromArgb((byte)Math.Round(alpha * 255), drawn.R, drawn.G, drawn.B));
            _ghost = null;
        }
        int ghostAlpha = Math.Clamp(options.GhostAlpha, 0, 255);
        if (_ghost == null || ghostAlpha != _cachedGhostAlpha)
        {
            _cachedGhostAlpha = ghostAlpha;
            _ghost = Freeze(Color.FromArgb((byte)Math.Round(ghostAlpha / 255.0 * alpha * 255), drawn.R, drawn.G, drawn.B));
        }
        // 落点跟柱子用同一个透明度。
        double peakAlpha = alpha;
        if (_peak == null || drawn != _cachedPeak || peakAlpha != _cachedPeakAlpha)
        {
            _cachedPeak = drawn;
            _cachedPeakAlpha = peakAlpha;
            _peak = Freeze(Color.FromArgb((byte)Math.Round(peakAlpha * 255), drawn.R, drawn.G, drawn.B));
        }

        var fast = DebugFast ?? _service.Read();
        var slow = DebugSlow ?? _service.Read(true);
        // 频段数可能少于柱子数：镜像模式下左右两半共用同一组频段。
        int bands = fast.Length;
        int count = Math.Max(1, options.Mirror ? options.Bars : bands);
        if (bands == 0) return;

        double gap = Math.Max(0, options.Gap);
        double radius = Math.Max(0, options.CornerRadius);
        double totalGap = gap * (count - 1);
        double barWidth = Math.Max(1.0, (width - totalGap) / count);
        bool mirrored = options.Mirror;
        // 量化档数（0/1 = 平滑）。原版「段落」就是 round(v*20)/20，只作用在实心柱上。
        int steps = Math.Clamp(options.Steps, 0, 60);
        double thickness = Math.Clamp(options.PeakThickness, 1, 16);

        for (int i = 0; i < count; i++)
        {
            int source = i;
            if (mirrored)
            {
                // i=0 和 i=count-1 是最外侧的高频，中间是低频。
                // 按比例摊到 0..bands-1：以前用"到中心的距离直接取整"，39 个频段里会有一半
                // 因为银行家舍入被跳过、另一半被画两遍，看起来又糊又平。
                double half = (count - 1) / 2.0;
                double t = half < 0.5 ? 0 : Math.Abs(i - half) / half;
                source = (int)Math.Round(t * (bands - 1));
            }
            source = Math.Clamp(source, 0, bands - 1);

            double x = i * (barWidth + gap);
            double value = fast[source];
            if (steps > 1) value = Math.Round(value * steps) / steps;
            double solid = height * value;
            double ghost = options.Ghost ? height * slow[source] : 0;

            if (ghost > solid + 0.5)
                DrawBar(dc, _ghost!, x, barWidth, height, ghost - solid, solid, radius);
            if (solid > 0.5)
                DrawBar(dc, _fill!, x, barWidth, height, solid, 0, radius);

            // 落点：慢衰减那一路的顶端。快回落时它和柱子脱开，看起来就是一颗往下掉的峰值点。
            if (options.Peak && slow[source] > 0.002)
            {
                double top = height - height * slow[source];
                double peakHeight = Math.Min(thickness, height - top);
                if (peakHeight > 0.5)
                    dc.DrawRectangle(_peak!, null, new Rect(x, top, barWidth, peakHeight));
            }
        }
    }

    private static void DrawBar(DrawingContext dc, Brush brush, double x, double w, double height,
        double h, double bottomOffset, double radius)
    {
        if (h <= 0.5) return;
        double top = height - bottomOffset - h;
        if (radius <= 0.5)
        {
            dc.DrawRectangle(brush, null, new Rect(x, top, w, h));
            return;
        }
        double r = Math.Min(radius, Math.Min(w / 2, h / 2));
        dc.DrawRoundedRectangle(brush, null, new Rect(x, top, w, h), r, r);
    }

    private static SolidColorBrush Freeze(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

}