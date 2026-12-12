using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace TranSnowEmber;

internal static class QuietMotion
{
    // Animate pixel offsets only. Logical item scrolling and trackpad deltas stay native.
    private static readonly DependencyProperty Offset = DependencyProperty.RegisterAttached(
        "Offset", typeof(double), typeof(QuietMotion), new PropertyMetadata(0d, (sender, args) =>
            ((ScrollViewer)sender).ScrollToVerticalOffset((double)args.NewValue)));
    private static readonly DependencyProperty Destination = DependencyProperty.RegisterAttached(
        "Destination", typeof(double), typeof(QuietMotion), new PropertyMetadata(double.NaN));

    public static void Wheel(object sender, MouseWheelEventArgs e)
    {
        if (!SystemParameters.ClientAreaAnimation || Keyboard.Modifiers != ModifierKeys.None ||
            e.OriginalSource is not Visual source) return;
        DependencyObject? current = source;
        while (current != null && current is not ScrollViewer)
            current = VisualTreeHelper.GetParent(current);
        if (current is not ScrollViewer viewer || viewer.ScrollableHeight <= 0) return;
        if (viewer.CanContentScroll && viewer.TemplatedParent is not ListBox { Name: "RecordsList" }) return;
        if (viewer.TemplatedParent is ComboBox) return;
        if (Math.Abs(e.Delta) < 120)
        {
            Stop(viewer);
            return;
        }
        var start = viewer.VerticalOffset;
        var last = (double)viewer.GetValue(Destination);
        var lines = SystemParameters.WheelScrollLines;
        var distance = lines < 0 ? viewer.ViewportHeight : 20 * lines;
        var origin = double.IsNaN(last) || Math.Sign(last - start) == Math.Sign(e.Delta) ? start : last;
        var target = Math.Clamp(origin - distance * e.Delta / 120d, 0, viewer.ScrollableHeight);
        e.Handled = true;
        viewer.SetValue(Destination, target);
        var motion = new DoubleAnimation(start, target, TimeSpan.FromMilliseconds(140))
            { EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut } };
        motion.Completed += (_, _) => Stop(viewer);
        viewer.BeginAnimation(Offset, motion);
    }

    public static void Reset(ScrollViewer viewer)
    {
        Stop(viewer);
        viewer.ScrollToTop();
    }

    private static void Stop(ScrollViewer viewer)
    {
        if (double.IsNaN((double)viewer.GetValue(Destination))) return;
        viewer.SetValue(Offset, viewer.GetValue(Offset));
        viewer.BeginAnimation(Offset, null);
        viewer.ClearValue(Destination);
    }

    public static void Press(FrameworkElement element)
    {
        if (!SystemParameters.ClientAreaAnimation || !element.RenderTransform.Value.IsIdentity && element.RenderTransform is not ScaleTransform) return;
        var scale = new ScaleTransform();
        element.RenderTransformOrigin = new Point(.5, .5);
        element.RenderTransform = scale;
        var bounce = new DoubleAnimation(.965, 1, TimeSpan.FromMilliseconds(165))
            { EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop };
        scale.BeginAnimation(ScaleTransform.ScaleXProperty, bounce);
        scale.BeginAnimation(ScaleTransform.ScaleYProperty, bounce);
    }

    public static void Enter(FrameworkElement element)
    {
        if (!SystemParameters.ClientAreaAnimation || !element.IsLoaded) return;
        var offset = new TranslateTransform();
        element.RenderTransform = offset;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        offset.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(185))
            { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
        element.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(.58, 1, TimeSpan.FromMilliseconds(145))
            { EasingFunction = ease, FillBehavior = FillBehavior.Stop });
    }
}
