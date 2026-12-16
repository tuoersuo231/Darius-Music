using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Effects;

namespace CurrentLyrics.Services;

/// <summary>
/// Per-menu glass resources. The standard ContextMenu template is rendered inside a Popup's own
/// namescope, where DynamicResource lookups are unreliable; these attached properties let the
/// template bind to the ContextMenu itself, and the code that opens the menu can supply a live
/// VisualBrush crop of the main window plus a tint and blur.
/// </summary>
public static class GlassMenuProps
{
    public static readonly DependencyProperty BackdropProperty = DependencyProperty.RegisterAttached(
        "Backdrop", typeof(Brush), typeof(GlassMenuProps), new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty TintProperty = DependencyProperty.RegisterAttached(
        "Tint", typeof(Brush), typeof(GlassMenuProps), new FrameworkPropertyMetadata(null));

    public static readonly DependencyProperty BackdropEffectProperty = DependencyProperty.RegisterAttached(
        "BackdropEffect", typeof(Effect), typeof(GlassMenuProps), new FrameworkPropertyMetadata(null));

    public static Brush? GetBackdrop(DependencyObject element) => (Brush?)element.GetValue(BackdropProperty);
    public static void SetBackdrop(DependencyObject element, Brush? value) => element.SetValue(BackdropProperty, value);

    public static Brush? GetTint(DependencyObject element) => (Brush?)element.GetValue(TintProperty);
    public static void SetTint(DependencyObject element, Brush? value) => element.SetValue(TintProperty, value);

    public static Effect? GetBackdropEffect(DependencyObject element) => (Effect?)element.GetValue(BackdropEffectProperty);
    public static void SetBackdropEffect(DependencyObject element, Effect? value) => element.SetValue(BackdropEffectProperty, value);
}
