using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using CurrentLyrics.Views;

namespace CurrentLyrics.Controls;

/// <summary>
/// A small per-button hover glass surface. At rest the host Button renders its old, ordinary
/// (borderless) look. When the mouse enters, the layer borrows a crop of the real window content
/// behind the button, bends it near the rounded edge, and paints that as the button's glass.
///
/// It deliberately uses a CPU snapshot of a small region (not a full-window shader): the requested
/// behaviour is a hover-only, one-button-at-a-time effect, and buttons are small. That keeps the
/// smooth desktop route of the rejected A/B experiments out completely.
/// </summary>
public sealed class GlassRefractionLayer : FrameworkElement
{
    public static readonly DependencyProperty CornerRadiusProperty =
        DependencyProperty.Register(nameof(CornerRadius), typeof(double), typeof(GlassRefractionLayer),
            new FrameworkPropertyMetadata(10.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty BandProperty =
        DependencyProperty.Register(nameof(Band), typeof(double), typeof(GlassRefractionLayer),
            new FrameworkPropertyMetadata(18.0, FrameworkPropertyMetadataOptions.AffectsRender));

    public static readonly DependencyProperty StrengthProperty =
        DependencyProperty.Register(nameof(Strength), typeof(double), typeof(GlassRefractionLayer),
            new FrameworkPropertyMetadata(18.0, FrameworkPropertyMetadataOptions.AffectsRender));

    private BitmapSource? _glass;
    private Button? _mouseButton;
    private bool _mouseHooked;
    private Border? _background;
    private object? _backgroundLocalOpacity;

    public GlassRefractionLayer()
    {
        IsHitTestVisible = false;
        SnapsToDevicePixels = true;
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                _glass = null;
                RestoreBackground();
                return;
            }
            RefreshGlass();
        };
        Loaded += (_, _) => AttachMouse();
        Unloaded += (_, _) =>
        {
            DetachMouse();
            RestoreBackground();
        };
    }

    private void AttachMouse()
    {
        if (_mouseHooked) return;
        var button = FindButton();
        if (button == null) return;
        _mouseButton = button;
        button.MouseEnter += OnButtonMouseEnter;
        button.MouseLeave += OnButtonMouseLeave;
        _mouseHooked = true;
        if (button.IsMouseOver) Visibility = Visibility.Visible;
    }

    private void DetachMouse()
    {
        if (_mouseButton != null)
        {
            _mouseButton.MouseEnter -= OnButtonMouseEnter;
            _mouseButton.MouseLeave -= OnButtonMouseLeave;
        }
        _mouseButton = null;
        _mouseHooked = false;
    }

    private void OnButtonMouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        Visibility = Visibility.Visible;
    }

    private void OnButtonMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        Visibility = Visibility.Collapsed;
    }

    /// <summary>Mirrors the host button's rounded rectangle in DIPs.</summary>
    public double CornerRadius { get => (double)GetValue(CornerRadiusProperty); set => SetValue(CornerRadiusProperty, value); }

    /// <summary>How far inward from the edge the bend extends, in DIPs.</summary>
    public double Band { get => (double)GetValue(BandProperty); set => SetValue(BandProperty, value); }

    /// <summary>Maximum displaced sample distance at the edge, in DIPs.</summary>
    public double Strength { get => (double)GetValue(StrengthProperty); set => SetValue(StrengthProperty, value); }

    protected override void OnVisualParentChanged(DependencyObject? oldParent)
    {
        base.OnVisualParentChanged(oldParent);
        RestoreBackground();
        DetachMouse();
        _glass = null;
        AttachMouse();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        if (_glass != null && ActualWidth > 1 && ActualHeight > 1)
            drawingContext.DrawImage(_glass, new Rect(0, 0, ActualWidth, ActualHeight));
    }

    private void RefreshGlass()
    {
        try
        {
            _glass = null;
            var host = FindHost();
            if (host == null || !host.IsInAppGlassMode) return;
            var button = FindButton();
            if (button == null || !button.IsEnabled || button.ActualWidth < 2 || button.ActualHeight < 2) return;

            var root = host.GlassRootVisual;
            var scale = VisualTreeHelper.GetDpi(this).DpiScaleX;
            if (scale < 0.1) scale = 1.0;

            double width = button.ActualWidth;
            double height = button.ActualHeight;
            double radius = Math.Min(CornerRadius, Math.Min(width, height) / 2.0);
            double band = Math.Min(Band, Math.Min(width, height) * 0.44);
            double strength = Math.Min(Strength, Math.Min(width, height) * 0.44);
            double pad = Math.Ceiling(Math.Max(strength, 2.0)) + 2.0;

            var origin = button.TranslatePoint(new Point(0, 0), root);
            int outW = Math.Max(1, (int)Math.Ceiling(width * scale));
            int outH = Math.Max(1, (int)Math.Ceiling(height * scale));
            int inW = Math.Max(1, (int)Math.Ceiling((width + pad * 2) * scale));
            int inH = Math.Max(1, (int)Math.Ceiling((height + pad * 2) * scale));

            // Hide the button itself while sampling: the glass must show what is actually behind it,
            // not a blurred copy of the button's own old pixels. Opacity keeps the layout in place and
            // ClearValue/restore keeps style-driven Opacity (disabled / row-hover states) intact.
            object localOpacity = button.ReadLocalValue(UIElement.OpacityProperty);
            var visual = new DrawingVisual();
            using (var dc = visual.RenderOpen())
            {
                var brush = new VisualBrush(root)
                {
                    ViewboxUnits = BrushMappingMode.Absolute,
                    Viewbox = new Rect(origin.X - pad, origin.Y - pad, width + pad * 2, height + pad * 2),
                    Stretch = Stretch.Fill,
                };
                dc.DrawRectangle(brush, null, new Rect(0, 0, inW, inH));
            }

            try
            {
                button.Opacity = 0;
                var capture = new RenderTargetBitmap(inW, inH, 96, 96, PixelFormats.Pbgra32);
                capture.Render(visual);
                var pixels = new byte[inW * inH * 4];
                capture.CopyPixels(pixels, inW * 4, 0);
                _glass = Refract(pixels, inW, inH, outW, outH, scale, pad, radius, band, strength);
            }
            finally
            {
                if (localOpacity == DependencyProperty.UnsetValue)
                    button.ClearValue(UIElement.OpacityProperty);
                else if (localOpacity is double d)
                    button.Opacity = d;
                else
                    button.SetValue(UIElement.OpacityProperty, localOpacity);
            }
            if (_glass != null)
            {
                // The glass replaces the old button background while hovered; keeping the old
                // accent fill under the anti-aliased rim would read as a bright outline.
                HideBackground(button);
                InvalidateVisual();
            }
        }
        catch
        {
            _glass = null;
        }
    }

    private void HideBackground(Button button)
    {
        RestoreBackground();
        if (button.Template?.FindName("bd", button) is not Border background) return;
        _backgroundLocalOpacity = background.ReadLocalValue(UIElement.OpacityProperty);
        _background = background;
        background.Opacity = 0;
    }

    private void RestoreBackground()
    {
        if (_background == null) return;
        if (_backgroundLocalOpacity == DependencyProperty.UnsetValue)
            _background.ClearValue(UIElement.OpacityProperty);
        else if (_backgroundLocalOpacity is double value)
            _background.Opacity = value;
        else
            _background.SetValue(UIElement.OpacityProperty, _backgroundLocalOpacity);
        _background = null;
        _backgroundLocalOpacity = null;
    }

    private MainWindow? FindHost()
    {
        for (DependencyObject? node = this; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is MainWindow main) return main;
        var window = Window.GetWindow(this);
        return window as MainWindow ?? window?.Owner as MainWindow;
    }

    private Button? FindButton()
    {
        for (DependencyObject? node = this; node != null; node = VisualTreeHelper.GetParent(node))
            if (node is Button button) return button;
        return null;
    }

    private static BitmapSource Refract(byte[] source, int inW, int inH, int outW, int outH,
        double scale, double padDip, double radiusDip, double bandDip, double strengthDip)
    {
        double pad = padDip * scale;
        double band = Math.Max(1, bandDip * scale);
        double strength = Math.Max(0, strengthDip * scale);
        double radius = radiusDip * scale;
        double halfW = outW / 2.0, halfH = outH / 2.0;

        var dst = new byte[outW * outH * 4];
        for (int y = 0; y < outH; y++)
        {
            double py = y + 0.5;
            for (int x = 0; x < outW; x++)
            {
                double px = x + 0.5;
                double sd = RoundedBoxSdf(px - halfW, py - halfH, halfW, halfH, radius);
                double mask = Math.Clamp(0.5 - sd, 0, 1);
                if (mask <= 0) continue;

                double edge = -sd;
                double sx = pad + px;
                double sy = pad + py;
                if (edge < band)
                {
                    double nx = 0, ny = 0;
                    if (edge > 0)
                    {
                        const double e = 0.5;
                        double dx = RoundedBoxSdf(px - halfW + e, py - halfH, halfW, halfH, radius)
                                  - RoundedBoxSdf(px - halfW - e, py - halfH, halfW, halfH, radius);
                        double dy = RoundedBoxSdf(px - halfW, py - halfH + e, halfW, halfH, radius)
                                  - RoundedBoxSdf(px - halfW, py - halfH - e, halfW, halfH, radius);
                        double len = Math.Sqrt(dx * dx + dy * dy);
                        if (len > 1e-6) { nx = dx / len; ny = dy / len; }
                    }
                    double t = Math.Clamp(1 - edge / band, 0, 1);
                    double warp = t * t * (3 - 2 * t);
                    sx += nx * strength * warp;
                    sy += ny * strength * warp;
                }

                if (!Sample(source, inW, inH, sx, sy, out double sr, out double sg, out double sb, out double sa))
                    continue;

                // Colourless lens: the backdrop is only displaced, never tinted.
                int o = (y * outW + x) * 4;
                double alpha = sa * mask;
                dst[o + 0] = (byte)Math.Clamp(sb * alpha, 0, 255);
                dst[o + 1] = (byte)Math.Clamp(sg * alpha, 0, 255);
                dst[o + 2] = (byte)Math.Clamp(sr * alpha, 0, 255);
                dst[o + 3] = (byte)Math.Clamp(alpha * 255.0, 0, 255);
            }
        }

        var image = BitmapSource.Create(outW, outH, 96, 96, PixelFormats.Pbgra32, null, dst, outW * 4);
        image.Freeze();
        return image;
    }

    private static double RoundedBoxSdf(double px, double py, double halfW, double halfH, double radius)
    {
        double qx = Math.Abs(px) - halfW + radius;
        double qy = Math.Abs(py) - halfH + radius;
        double ax = Math.Max(qx, 0), ay = Math.Max(qy, 0);
        return Math.Min(Math.Max(qx, qy), 0) + Math.Sqrt(ax * ax + ay * ay) - radius;
    }

    private static bool Sample(byte[] source, int width, int height, double x, double y,
        out double r, out double g, out double b, out double a)
    {
        // Pixel centres at +0.5.
        double fx = x - 0.5, fy = y - 0.5;
        int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
        if (x0 < 0) x0 = 0;
        if (y0 < 0) y0 = 0;
        if (x0 >= width - 1) x0 = width - 2;
        if (y0 >= height - 1) y0 = height - 2;
        if (width < 2 || height < 2) { r = g = b = a = 0; return false; }
        double tx = Math.Clamp(fx - x0, 0, 1), ty = Math.Clamp(fy - y0, 0, 1);

        double r0 = 0, g0 = 0, b0 = 0, a0 = 0, r1 = 0, g1 = 0, b1 = 0, a1 = 0;
        Accumulate(source, width, x0, y0, out r0, out g0, out b0, out a0);
        Accumulate(source, width, x0 + 1, y0, out r1, out g1, out b1, out a1);
        double ra = r0 + (r1 - r0) * tx, ga = g0 + (g1 - g0) * tx, ba = b0 + (b1 - b0) * tx, aa = a0 + (a1 - a0) * tx;
        Accumulate(source, width, x0, y0 + 1, out r0, out g0, out b0, out a0);
        Accumulate(source, width, x0 + 1, y0 + 1, out r1, out g1, out b1, out a1);
        double rb = r0 + (r1 - r0) * tx, gb = g0 + (g1 - g0) * tx, bb = b0 + (b1 - b0) * tx, ab = a0 + (a1 - a0) * tx;
        r = ra + (rb - ra) * ty;
        g = ga + (gb - ga) * ty;
        b = ba + (bb - ba) * ty;
        a = aa + (ab - aa) * ty;
        return a > 0.001;
    }

    private static void Accumulate(byte[] source, int width, int x, int y,
        out double r, out double g, out double b, out double a)
    {
        int o = (y * width + x) * 4;
        double alpha = source[o + 3] / 255.0;
        a = alpha;
        if (alpha <= 0.001) { r = g = b = 0; return; }
        // Pbgra32 -> straight, kept on the 0..255 scale used by the final byte write below.
        b = source[o + 0] / alpha;
        g = source[o + 1] / alpha;
        r = source[o + 2] / alpha;
    }
}
