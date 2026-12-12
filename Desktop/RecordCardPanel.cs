using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace TranSnowEmber;

/// <summary>Arranges uniformly sized record cards and realizes the rows near the viewport.</summary>
public sealed class RecordCardPanel : VirtualizingPanel, IScrollInfo
{
    private const double RowHeight = 125;
    private const double TwoColumnWidth = 546;
    private const double LineStep = 16;
    private int columns = 1;
    private double itemWidth;

    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public double ExtentWidth => ViewportWidth;
    public double ExtentHeight { get; private set; }
    public double ViewportWidth { get; private set; }
    public double ViewportHeight { get; private set; }
    public double HorizontalOffset => 0;
    public double VerticalOffset { get; private set; }
    public ScrollViewer? ScrollOwner { get; set; }

    protected override Size MeasureOverride(Size available)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        var count = owner?.Items.Count ?? 0;
        var width = double.IsFinite(available.Width) ? available.Width : TwoColumnWidth;
        var previousColumns = columns;
        var narrowWindow = Window.GetWindow(this) is { ActualWidth: > 0 and <= 920 };
        columns = !narrowWindow && width >= TwoColumnWidth ? 2 : 1;
        itemWidth = width / columns;
        var extent = Math.Ceiling(count / (double)columns) * RowHeight;
        var height = double.IsFinite(available.Height) ? available.Height : Math.Min(720, extent);
        var offset = previousColumns == columns ? VerticalOffset :
            Math.Floor(Math.Floor(VerticalOffset / RowHeight) * previousColumns / columns) * RowHeight;
        offset = Math.Clamp(offset, 0, Math.Max(0, extent - height));
        if (extent != ExtentHeight || width != ViewportWidth || height != ViewportHeight || offset != VerticalOffset)
        {
            ExtentHeight = extent;
            ViewportWidth = width;
            ViewportHeight = height;
            VerticalOffset = offset;
            ScrollOwner?.InvalidateScrollInfo();
        }

        var start = Math.Max(0, (int)(offset / RowHeight) - 1) * columns;
        var end = Math.Min(count, ((int)Math.Ceiling((offset + height) / RowHeight) + 1) * columns);
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        for (var childIndex = children.Count - 1; childIndex >= 0; childIndex--)
        {
            var position = new GeneratorPosition(childIndex, 0);
            var item = generator.IndexFromGeneratorPosition(position);
            if (item >= start && item < end || children[childIndex].IsKeyboardFocusWithin) continue;
            generator.Remove(position, 1);
            RemoveInternalChildRange(childIndex, 1);
        }

        if (start < end)
        {
            var position = generator.GeneratorPositionFromIndex(start);
            var childIndex = position.Offset == 0 ? position.Index : position.Index + 1;
            using var generation = generator.StartAt(position, GeneratorDirection.Forward, true);
            for (var item = start; item < end; item++, childIndex++)
            {
                if (generator.GenerateNext(out var isNew) is not UIElement child) break;
                if (isNew)
                {
                    InsertInternalChild(childIndex, child);
                    generator.PrepareItemContainer(child);
                }
                child.Measure(new Size(itemWidth, RowHeight));
            }
        }
        return new Size(width, Math.Min(height, extent));
    }

    // Resolve the destination against the fixed grid, never an animating child.
    internal int DropIndex(Point point, int count)
    {
        if (itemWidth <= 0 || point.X < 0 || point.X >= ViewportWidth || point.Y < 0 || point.Y >= ViewportHeight)
            return -1;
        int row = (int)((point.Y + VerticalOffset) / RowHeight);
        int first = row * columns;
        return first >= count ? -1 : Math.Min(count - 1, first + (int)(point.X / itemWidth));
    }

    private readonly Dictionary<object, Point> previous = [];

    internal void PrepareReflow(object lifted)
    {
        if (!SystemParameters.ClientAreaAnimation) return;
        foreach (FrameworkElement child in InternalChildren)
            if (child.DataContext is { } data && data != lifted)
                previous[data] = child.TranslatePoint(new Point(), this);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        for (var childIndex = 0; childIndex < InternalChildren.Count; childIndex++)
        {
            var item = ItemContainerGenerator.IndexFromGeneratorPosition(new GeneratorPosition(childIndex, 0));
            if (item >= 0)
                InternalChildren[childIndex].Arrange(new Rect(item % columns * itemWidth,
                    item / columns * RowHeight - VerticalOffset, itemWidth, RowHeight));
            if (InternalChildren[childIndex] is FrameworkElement child && child.DataContext is { } data &&
                previous.TryGetValue(data, out var old))
            {
                var delta = old - VisualTreeHelper.GetOffset(child);
                if (Math.Abs(delta.X) < 1 && Math.Abs(delta.Y) < 1) continue;
                var shift = new TranslateTransform();
                child.RenderTransform = shift;
                void Slide(DependencyProperty property, double from) =>
                    shift.BeginAnimation(property, new DoubleAnimation(from, 0, TimeSpan.FromMilliseconds(170))
                    {
                        EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
                        FillBehavior = FillBehavior.Stop
                    });
                Slide(TranslateTransform.XProperty, delta.X);
                Slide(TranslateTransform.YProperty, delta.Y);
            }
        }
        previous.Clear();
        return finalSize;
    }

    protected override void OnItemsChanged(object sender, ItemsChangedEventArgs args)
    {
        if (args.Action is NotifyCollectionChangedAction.Remove or NotifyCollectionChangedAction.Replace or NotifyCollectionChangedAction.Move
            && args.ItemUICount > 0)
        {
            var position = args.Action == NotifyCollectionChangedAction.Move ? args.OldPosition : args.Position;
            RemoveInternalChildRange(position.Index, args.ItemUICount);
        }
    }

    protected override void BringIndexIntoView(int index)
    {
        if (index < 0 || index >= (ItemsControl.GetItemsOwner(this)?.Items.Count ?? 0)) return;
        Reveal(index / columns * RowHeight, RowHeight);
        UpdateLayout();
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (rectangle.IsEmpty || visual == this || !IsAncestorOf(visual)) return Rect.Empty;
        var bounds = visual.TransformToAncestor(this).TransformBounds(rectangle);
        var oldOffset = VerticalOffset;
        Reveal(bounds.Top + oldOffset, bounds.Height);
        bounds.Offset(0, oldOffset - VerticalOffset);
        bounds.Intersect(new Rect(new Size(ViewportWidth, ViewportHeight)));
        return bounds;
    }

    private void Reveal(double top, double height)
    {
        if (top < VerticalOffset || height > ViewportHeight) SetVerticalOffset(top);
        else if (top + height > VerticalOffset + ViewportHeight)
            SetVerticalOffset(top + height - ViewportHeight);
    }

    public void SetVerticalOffset(double offset)
    {
        if (double.IsNaN(offset)) return;
        offset = Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        if (offset == VerticalOffset) return;
        VerticalOffset = offset;
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    public void LineUp() => SetVerticalOffset(VerticalOffset - LineStep);
    public void LineDown() => SetVerticalOffset(VerticalOffset + LineStep);
    public void MouseWheelUp() => SetVerticalOffset(VerticalOffset - WheelStep);
    public void MouseWheelDown() => SetVerticalOffset(VerticalOffset + WheelStep);
    public void PageUp() => SetVerticalOffset(VerticalOffset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(VerticalOffset + ViewportHeight);
    private double WheelStep => SystemParameters.WheelScrollLines < 0 ? ViewportHeight : SystemParameters.WheelScrollLines * LineStep;
    public void SetHorizontalOffset(double offset) { }
    public void LineLeft() { }
    public void LineRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void PageLeft() { }
    public void PageRight() { }
}
