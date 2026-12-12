using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace TranSnowEmber;

// The grid measures wrapped text first. Connect the arranged nodes, including uneven branches.
internal sealed class RouteMap : Grid
{
    private readonly List<(Button From, Button To, string Color, bool Pending)> edges = [];
    private (Point A, Point B)[] positions = [];
    private Button origin = null!;

    public RouteMap()
    {
        foreach (var weight in new[] { 1.13, .84, 1.03 })
            ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(weight, GridUnitType.Star) });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        int column = 0;
        foreach (string title in new[] { "01   起点论文", "02   学习疑问", "03   关联资料" })
        {
            var label = Label(title);
            if (column == 1) label.HorizontalAlignment = HorizontalAlignment.Center;
            Place(label, 0, column++);
        }
    }

    private static TextBlock Label(string text)
    {
        var label = new TextBlock { Text = text, FontSize = 11, Margin = new Thickness(0, 7, 0, 0), VerticalAlignment = VerticalAlignment.Center };
        label.SetResourceReference(TextBlock.ForegroundProperty, "EmberMuted");
        return label;
    }

    private void Place(FrameworkElement element, int row, int column)
    {
        SetColumn(element, column);
        SetRow(element, row);
        element.Margin = new Thickness(9, row == 0 ? 12 : 5, 9, 5);
        Children.Add(element);
    }

    public void Start(Button paper, string label)
    {
        ((TextBlock)Children[0]).Text = $"01   {label}";
        origin = paper;
        origin.MaxWidth = 355;
        Place(origin, 1, 0);
    }

    public void AddLane(Button question, List<Button> documents, string color, bool pending = false)
    {
        int row = RowDefinitions.Count;
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        question.HorizontalAlignment = HorizontalAlignment.Center;
        question.MinWidth = 94;
        Place(question, row, 1);
        edges.Add((origin, question, color, pending));
        var stack = new StackPanel { VerticalAlignment = VerticalAlignment.Center, MaxWidth = 350 };
        if (documents.Count == 0) stack.Children.Add(Label("暂无关联资料"));
        foreach (var button in documents)
        {
            button.Margin = new Thickness(0, 2, 0, 2);
            stack.Children.Add(button);
            edges.Add((question, button, color, pending));
        }
        Place(stack, row, 2);
    }

    public void Finish()
    {
        if (RowDefinitions.Count == 1)
        {
            RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var hint = Label("添加阅读疑问后可关联资料。");
            SetColumnSpan(hint, 2);
            Place(hint, 1, 1);
        }
        SetRowSpan(origin, RowDefinitions.Count - 1);
    }

    public void Spread(bool focused)
    {
        if (!focused) return;
        foreach (var row in RowDefinitions.Skip(1)) row.Height = new GridLength(1, GridUnitType.Star);
    }

    protected override Size ArrangeOverride(Size arrangeSize)
    {
        var result = base.ArrangeOverride(arrangeSize);
        // The canvas may keep its size while wrapped labels change individual row heights.
        var endpoints = edges.Select(edge => (
            edge.From.TranslatePoint(new Point(edge.From.ActualWidth, edge.From.ActualHeight / 2), this),
            edge.To.TranslatePoint(new Point(0, edge.To.ActualHeight / 2), this))).ToArray();
        if (!positions.SequenceEqual(endpoints))
        {
            positions = endpoints;
            InvalidateVisual();
        }
        return result;
    }

    protected override void OnRender(DrawingContext dc)
    {
        base.OnRender(dc);
        var dots = new DrawingBrush(new GeometryDrawing(WorkspaceTheme.Brush("RouteDot"), null,
            new EllipseGeometry(new Point(8, 8), .85, .85)))
        {
            TileMode = TileMode.Tile, ViewportUnits = BrushMappingMode.Absolute, ViewboxUnits = BrushMappingMode.Absolute,
            Viewbox = new Rect(0, 0, 16, 16), Viewport = new Rect(0, 0, 16, 16)
        };
        dc.DrawRectangle(dots, null, new Rect(RenderSize));
        dc.PushOpacity(.84);
        for (int i = 0; i < positions.Length; i++)
        {
            var (a, b) = positions[i];
            var (_, _, color, pending) = edges[i];
            var ink = WorkspaceTheme.Brush(color);
            var pen = new Pen(ink, 1.6);
            if (pending) pen.DashStyle = DashStyles.Dash;
            double bend = (b.X - a.X) * .54;
            var line = new StreamGeometry();
            using (var path = line.Open())
            {
                path.BeginFigure(a, false, false);
                path.BezierTo(new Point(a.X + bend, a.Y), new Point(b.X - bend, b.Y), b, true, false);
            }
            dc.DrawGeometry(null, pen, line);
            dc.DrawEllipse(ink, null, a, 2.4, 2.4);
            dc.DrawEllipse(ink, null, b, 2.4, 2.4);
        }
        dc.Pop();
    }
}
