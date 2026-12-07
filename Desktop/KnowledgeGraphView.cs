using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;

namespace TranSnowEmber;

public sealed class KnowledgeGraphView : UserControl
{
    private sealed class Vertex
    {
        public required string Id;
        public required string Title;
        public StudyRecord? Record;
        public bool IsPaper => Record?.Kind == "paper";
        public bool IsTopic => Record == null;
        public List<Vertex> Neighbors { get; } = new();
        public Border Marker { get; } = new();
        public Button Button { get; } = new();
        public Point Position;
        public Point Home;
        public double Width;
        public double Radius;
    }

    private sealed record Link(Vertex From, Vertex To, bool Topic, Line Line);

    private readonly Canvas world = new() { ClipToBounds = false };
    private readonly Grid viewport = new() { ClipToBounds = true, MinHeight = 130 };
    private readonly Button paperScope = new() { Content = "论文周边" };
    private readonly Button allScope = new() { Content = "全库" };
    private readonly ComboBox picker = new() { DisplayMemberPath = "Title", SelectedValuePath = "Id", MinWidth = 92, MaxWidth = 246 };
    private readonly CheckBox topics = new() { Content = "知识点", IsChecked = true, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock stats = new() { FontSize = 12, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock empty = new() { HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center, TextWrapping = TextWrapping.Wrap };
    private readonly List<Link> links = new();
    private readonly Dictionary<string, Vertex> nodes = new(StringComparer.Ordinal);
    private List<StudyRecord> records = new();
    private string signature = "";
    private string? selected, paperId;
    private bool library, updating, moved, holding, manualCamera;
    private Point down;
    private Vector translation, panStart;
    private double zoom = 1, fitZoom = 1;
    private Vertex? grabbed;
    private readonly Dictionary<Vertex,(Point Start,double Factor)> followers = new();

    public event Action<StudyRecord>? RecordSelected;

    public KnowledgeGraphView()
    {
        var layout = new Grid();
        layout.SetResourceReference(BackgroundProperty, "EmberSurface");
        viewport.SetResourceReference(Panel.BackgroundProperty, "EmberBackground");
        topics.SetResourceReference(ForegroundProperty, "EmberText");
        stats.SetResourceReference(TextBlock.ForegroundProperty, "EmberMuted");
        empty.SetResourceReference(TextBlock.ForegroundProperty, "EmberMuted");
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var toolbar = new WrapPanel { Margin = new Thickness(8, 5, 8, 5) };
        foreach (var button in new[] { paperScope, allScope })
        {
            button.SetResourceReference(StyleProperty, "ActionButton");
            button.Padding = new Thickness(9, 4, 9, 4);
            button.Margin = new Thickness(0, 1, 4, 1);
            toolbar.Children.Add(button);
        }
        AutomationProperties.SetName(picker, "起点论文");
        picker.SetResourceReference(StyleProperty, "Choice");
        picker.Margin = new Thickness(3, 1, 10, 1);
        toolbar.Children.Add(picker);
        toolbar.Children.Add(topics);
        layout.Children.Add(toolbar);

        viewport.Children.Add(world);
        viewport.Children.Add(empty);
        Grid.SetRow(viewport, 1);
        layout.Children.Add(viewport);
        var footer = new DockPanel { Margin = new Thickness(10, 6, 8, 6) };
        var controls = new StackPanel { Orientation = Orientation.Horizontal };
        AddControl(controls, "−", "缩小", () => ZoomBy(1 / 1.23, Center));
        AddControl(controls, "适应", "适应画布", Fit);
        AddControl(controls, "＋", "放大", () => ZoomBy(1.23, Center));
        AddControl(controls, "恢复排列", "恢复默认排列", () => { foreach (var n in nodes.Values) n.Position = n.Home; DrawPositions(); Fit(); });
        DockPanel.SetDock(controls, Dock.Right);
        footer.Children.Add(controls);
        stats.MinWidth = 0;
        stats.TextTrimming = TextTrimming.CharacterEllipsis;
        footer.Children.Add(stats);
        Grid.SetRow(footer, 2);
        layout.Children.Add(footer);
        Content = layout;

        paperScope.Click += (_, _) => { if (library) { library = false; Build(); } };
        allScope.Click += (_, _) => { if (!library) { library = true; Build(); } };
        picker.SelectionChanged += (_, _) => { if (!updating && picker.SelectedValue is string id) { paperId = id; Build(); } };
        topics.Click += (_, _) => Build();
        viewport.PreviewMouseLeftButtonDown += PointerDown;
        viewport.MouseMove += PointerMove;
        viewport.PreviewMouseLeftButtonUp += PointerUp;
        viewport.LostMouseCapture += (_, _) => { holding = false; followers.Clear(); };
        viewport.PreviewMouseWheel += (_, e) => { ZoomBy(Math.Pow(1.16,e.Delta / 120.0),e.GetPosition(viewport)); e.Handled = true; };
        viewport.PreviewKeyDown += NavigateGraph;
        viewport.SizeChanged += (_, e) =>
        {
            if (!manualCamera) Fit();
            else { translation += new Vector((e.NewSize.Width-e.PreviousSize.Width)/2,(e.NewSize.Height-e.PreviousSize.Height)/2); SetCamera(); }
        };
        ToolTipService.SetInitialShowDelay(viewport, 400);
        empty.Text = "暂无相关记录";
    }

    private static void AddControl(Panel host, string label, string name, Action handler)
    {
        var button = new Button { Content = label, Padding = new Thickness(6, 3, 6, 3), Margin = new Thickness(2,0,0,0), ToolTip = name, FontSize = 11 };
        button.SetResourceReference(StyleProperty, "ActionButton");
        AutomationProperties.SetName(button,name);
        button.Click += (_, _) => handler();
        host.Children.Add(button);
    }

    public void SetRecords(IEnumerable<StudyRecord> items)
    {
        var fresh = items.GroupBy(r => r.Id).Select(g => g.First()).OrderBy(r => r.Id, StringComparer.Ordinal).ToList();
        var stamp = System.Text.Json.JsonSerializer.Serialize(fresh.Select(r => new {r.Id, r.Title, r.Kind, r.Source, r.Tags, r.PaperIds,r.ReviewFirst}));
        records = fresh;
        if (stamp == signature)
        {
            foreach (var r in fresh) if (nodes.TryGetValue(r.Id, out var n)) n.Record = r;
            return;
        }
        signature = stamp;
        var papers = fresh.Where(r => r.Kind == "paper").OrderBy(r => r.Title).ToList();
        if (!papers.Any(p => p.Id == paperId))
            paperId = (papers.FirstOrDefault(p => p.Id == "seq-paper") ?? papers.FirstOrDefault())?.Id;
        paperScope.IsEnabled = papers.Count != 0;
        updating = true;
        picker.ItemsSource = papers;
        picker.SelectedValue = paperId;
        updating = false;
        Build();
    }

    public StudyRecord? CurrentRecord => selected != null && nodes.TryGetValue(selected, out var node) ? node.Record : null;

    public void SelectRecord(StudyRecord? record, bool followPaper)
    {
        if (record == null) return;
        if (followPaper && !library)
        {
            var candidate = record.Kind == "paper" ? record.Id : record.PaperIds
                .FirstOrDefault(id => records.Any(paper => paper.Id == id && paper.Kind == "paper"));
            if (candidate != null && candidate != paperId && records.Any(paper => paper.Id == candidate && paper.Kind == "paper"))
            {
                paperId = candidate;
                updating = true;
                picker.SelectedValue = paperId;
                updating = false;
                Build();
            }
        }

        if (selected == record.Id || !nodes.ContainsKey(record.Id)) return;
        selected = record.Id;
        Highlight();
    }

    private void Build()
    {
        if (holding) Mouse.Capture(null);
        var global = library || paperId == null;
        picker.Visibility = global ? Visibility.Collapsed : Visibility.Visible;
        paperScope.FontWeight = !global ? FontWeights.Bold : FontWeights.Normal;
        allScope.FontWeight = global ? FontWeights.Bold : FontWeights.Normal;
        paperScope.SetResourceReference(BackgroundProperty, global ? "EmberSurface" : "EmberSelected");
        allScope.SetResourceReference(BackgroundProperty, global ? "EmberSelected" : "EmberSurface");
        paperScope.SetResourceReference(ForegroundProperty, global ? "EmberMuted" : "EmberSupport");
        allScope.SetResourceReference(ForegroundProperty, global ? "EmberSupport" : "EmberMuted");
        world.Children.Clear(); nodes.Clear(); links.Clear();
        var visible = new HashSet<string>();
        var direct = records.Where(r => global || r.Id == paperId || r.PaperIds.Contains(paperId!)).ToList();
        foreach (var r in direct) { visible.Add(r.Id); foreach (var id in r.PaperIds) visible.Add(id); }
        foreach (var r in records.Where(r => visible.Contains(r.Id)))
            nodes[r.Id] = new Vertex { Id=r.Id, Title=r.Title, Record=r };
        var edges = new HashSet<(string,string)>();
        foreach (var r in direct)
        {
            var n = nodes[r.Id];
            foreach (var parent in r.PaperIds)
                if (nodes.TryGetValue(parent, out var p) && p.IsPaper && p != n && edges.Add((p.Id,n.Id))) AddEdge(p,n,false);
            if (topics.IsChecked != true) continue;
            foreach (var tag in r.Tags.Where(t => !string.IsNullOrWhiteSpace(t)).Distinct())
            {
                var id = "\0topic:" + tag;
                if (!nodes.TryGetValue(id,out var topic)) nodes[id] = topic = new Vertex { Id=id, Title=tag };
                if (edges.Add((n.Id,id))) AddEdge(n,topic,true);
            }
        }
        foreach (var node in nodes.Values) AddGlyph(node,!global && node.Id == paperId);
        ArrangeNodes(global);
        selected = nodes.ContainsKey(selected ?? "") ? selected : (global ? null : paperId);
        DrawPositions(); Highlight(); Fit();
        var count = nodes.Values.Count(n=>!n.IsTopic);
        stats.Text = $"{count} 份资料 · {nodes.Count-count} 个知识点";
        stats.ToolTip = "实线关联论文，虚线连接知识点。拖动节点带动周边，滚轮缩放。";
        empty.Text = "暂无相关记录";
        empty.Visibility = count==0 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AddEdge(Vertex a, Vertex b, bool topic)
    {
        a.Neighbors.Add(b); b.Neighbors.Add(a);
        var line = new Line { StrokeThickness=1.45, IsHitTestVisible=false };
        line.SetResourceReference(Shape.StrokeProperty, topic ? "EmberSupport" : "EmberMuted");
        if (topic) line.StrokeDashArray = new DoubleCollection {3,3};
        links.Add(new Link(a,b,topic,line)); world.Children.Add(line);
    }

    private static string ShortName(Vertex n)
    {
        // Keep the original title in the tooltip and accessible name.
        if (n.IsPaper) return n.Title switch {
            "Sequence to Sequence Learning with Neural Networks" => "Seq2seq · 双 LSTM",
            "Attention Is All You Need" => "Transformer",
            "Neural Machine Translation by Jointly Learning to Align and Translate" => "注意力与对齐",
            "Dense Passage Retrieval for Open-Domain Question Answering" => "DPR · 稠密检索",
            "BERT: Pre-training of Deep Bidirectional Transformers for Language Understanding" => "BERT",
            _ => n.Title
        };
        return n.Title;
    }

    private void AddGlyph(Vertex n, bool root)
    {
        var accent = n.IsPaper ? "EmberPaper" : n.Record?.Kind == "ai" ? "EmberSuccess" : "EmberSupport";
        var tint = n.IsPaper ? "EmberPaperTint" : n.Record?.Kind == "ai" ? "EmberSuccessTint" : "EmberSupportTint";
        n.Radius = root ? 17 : n.IsPaper ? 13 : 8;
        var title = (n.Record?.ReviewFirst == true ? "★ " : "")+ShortName(n);
        n.Width = Math.Clamp(title.Sum(c => c < 256 ? 7d : 11.5d) + 7,37,119);
        var symbol = n.IsPaper ? "▤" : n.IsTopic ? "◆" : n.Record?.Kind switch { "note"=>"▪","ai"=>"✧",_ when n.Record?.Source=="知乎"=>"知",_ when n.Record?.Source=="CSDN"=>"C",_=>"↗" };
        n.Marker.Width = n.Marker.Height = n.Radius*2;
        n.Marker.CornerRadius = new CornerRadius(n.IsTopic?3:n.Radius);
        n.Marker.SetResourceReference(Border.BackgroundProperty, tint);
        n.Marker.SetResourceReference(Border.BorderBrushProperty, accent);
        n.Marker.BorderThickness = new Thickness(1.3);
        n.Marker.HorizontalAlignment = HorizontalAlignment.Center;
        var mark = new TextBlock { Text=symbol, FontSize=root?16:10, TextAlignment=TextAlignment.Center, VerticalAlignment=VerticalAlignment.Center };
        mark.SetResourceReference(TextBlock.ForegroundProperty, accent);
        n.Marker.Child = mark;
        var view = new StackPanel {Width=n.Width, Background=Brushes.Transparent};
        view.Children.Add(n.Marker);
        var label = new TextBlock { Text=title, FontSize=11, TextTrimming=TextTrimming.CharacterEllipsis, TextAlignment=TextAlignment.Center, Margin=new Thickness(0,3,0,0) };
        label.SetResourceReference(TextBlock.ForegroundProperty, n.IsTopic||n.IsPaper?accent:"EmberText");
        view.Children.Add(label);
        var b=n.Button;
        b.Template = new ControlTemplate(typeof(Button)) { VisualTree = new FrameworkElementFactory(typeof(ContentPresenter)) };
        b.Content = view; b.Tag=n; b.Cursor=Cursors.Hand;
        b.ToolTip=n.Title; AutomationProperties.SetName(b,n.Title);
        b.Click += (_, _) => Choose(n);
        world.Children.Add(b);
    }

    private void Choose(Vertex n)
    {
        selected = n.Id; Highlight();
        if (n.Record != null)
        {
            var count = nodes.Values.Count(v=>!v.IsTopic);
            stats.Text = $"{count} 份资料 · {nodes.Count-count} 个知识点";
            RecordSelected?.Invoke(n.Record);
        }
        else stats.Text = $"{n.Title} · {n.Neighbors.Count} 份资料";
    }

    private void Highlight()
    {
        nodes.TryGetValue(selected ?? "",out var chosen);
        foreach (var n in nodes.Values)
        {
            n.Marker.BorderThickness=new Thickness(n==chosen?3:1.25);
            n.Button.Opacity=chosen==null||n==chosen||chosen.Neighbors.Contains(n)?1:.78;
        }
        foreach (var e in links)
            e.Line.Opacity=chosen==null?.65:e.From==chosen||e.To==chosen?1:.30;
    }
    private static void Orbit(IReadOnlyList<Vertex> items, Point center, double rx, double ry, double start, double arc)
    {
        for (var i=0;i<items.Count;i++)
        {
            double t=arc==Math.Tau?(double)i/items.Count:items.Count==1?.5:(double)i/(items.Count-1);
            var angle=start+t*arc;
            items[i].Position=new Point(center.X+rx*Math.Cos(angle),center.Y+ry*Math.Sin(angle));
        }
    }

    private static Point Mean(IEnumerable<Vertex> set)
    {
        var points=set.Select(n=>n.Position).ToList();
        return new Point(points.Average(p=>p.X),points.Average(p=>p.Y));
    }

    private static Rect Box(Vertex n,Point p) => new(p.X-n.Width/2-3,p.Y-n.Radius-4,n.Width+6,2*n.Radius+27);
    private void ArrangeNodes(bool global)
    {
        var seen=new HashSet<Vertex>();
        var components=new List<List<Vertex>>();
        var isolates=new List<Vertex>();
        foreach (var first in nodes.Values)
        {
            if (!seen.Add(first)) continue;
            if (first.Neighbors.Count==0) { isolates.Add(first); continue; }
            var group=new List<Vertex>{first};
            for (int i=0;i<group.Count;i++)
                foreach (var next in group[i].Neighbors)
                    if (seen.Add(next)) group.Add(next);
            ArrangeGroup(group,global?null:group.Find(n=>n.Id==paperId));
            components.Add(group);
        }
        components.Sort((a,b)=>b.Count.CompareTo(a.Count));
        if (isolates.Count>0)
        {
            var cols=(int)Math.Ceiling(Math.Sqrt(isolates.Count));
            for (var i=0;i<isolates.Count;i++) isolates[i].Position=new Point(137*(i%cols),74*(i/cols));
            components.Add(isolates);
        }
        if (components.Count==0) return;
        var boxes=components.Select(component=>
        {
            Rect bounds=Rect.Empty;
            foreach(var n in component) bounds.Union(Box(n,n.Position));
            return bounds;
        }).ToArray();
        var target=Math.Max(boxes.Max(r=>r.Width),Math.Sqrt(boxes.Sum(r=>(r.Width+25)*(r.Height+25))*1.65));
        double x=0,y=0,rowHeight=0;
        for (int i=0;i<components.Count;i++)
        {
            var b=boxes[i];
            if(x>0&&x+b.Width>target){x=0;y+=rowHeight+32;rowHeight=0;}
            foreach(var n in components[i])
                n.Home=n.Position=n.Position+new Vector(x-b.X,y-b.Y);
            rowHeight=Math.Max(rowHeight,b.Height);x+=b.Width+32;
        }
    }

    private static void ArrangeGroup(List<Vertex> group, Vertex? root)
    {
        // Place papers first, then their exclusive and shared documents, then nearby topics.
        var papers=group.Where(n=>n.IsPaper).OrderByDescending(n=>n.Neighbors.Count(p=>!p.IsTopic)).ThenBy(n=>n.Id,StringComparer.Ordinal).ToList();
        var rx=Math.Max(105,Math.Sqrt(group.Count)*54);
        var ry=Math.Max(78,Math.Sqrt(group.Count)*30);
        var placed=papers.ToHashSet();
        const double pi=Math.PI;
        if(root!=null)
        {
            root.Position=new Point();
            Orbit(papers.Where(n=>n!=root).ToList(),new Point(),rx,ry,-.32*pi,.64*pi);
        }
        else if(papers.Count==1) papers[0].Position=new Point();
        else Orbit(papers,new Point(),rx*.79,ry*.78,papers.Count==2?pi:-.78*pi,Math.Tau);

        // Vertices with more than one parent get a single place near their parents' midpoint.
        var members=group.Where(n=>!n.IsPaper&&!n.IsTopic)
            .Select(n=>(Node:n,Parents:n.Neighbors.Where(v=>v.IsPaper).OrderBy(v=>v.Id,StringComparer.Ordinal).ToList()))
            .Where(item=>item.Parents.Count>0)
            .GroupBy(item=>string.Join("\0",item.Parents.Select(p=>p.Id)));
        foreach (var bucket in members)
        {
            var owners=bucket.First().Parents;
            var list=bucket.Select(p=>p.Node).OrderBy(n=>n.Record?.Tags.LastOrDefault()).ThenBy(n=>n.Title).ToList();
            var center=Mean(owners);
            if(owners.Count==1)
            {
                var from=owners[0];
                var angle=root==from?pi:Math.Atan2(center.Y,center.X);
                var arc=papers.Count==1?Math.Tau:1.14*pi;
                var radius=Math.Max(65,Math.Sqrt(list.Count)*35);
                Orbit(list,center,papers.Count==1||root==from?rx*.7:radius*1.15,papers.Count==1||root==from?ry*.78:radius*.84,angle-arc/2,arc);
            }
            else
            {
                var delta=owners[^1].Position-owners[0].Position;
                var angle=Math.Atan2(delta.Y,delta.X)+pi/2;
                for(var i=0;i<list.Count;i++)
                {
                    var gap=(i-(list.Count-1)*.5)*48;
                    list[i].Position=center+new Vector(gap*Math.Cos(angle),gap*Math.Sin(angle));
                }
            }
            placed.UnionWith(list);
        }
        if(placed.Count==0)
        {
            var first=group.OrderByDescending(n=>n.Neighbors.Count).ThenBy(n=>n.Title).First();
            first.Position=new Point();placed.Add(first);
            Orbit(first.Neighbors,new Point(),rx*.66,ry*.68,-pi/2,Math.Tau);
            placed.UnionWith(first.Neighbors);
        }
        while(placed.Count<group.Count)
        {
            var wave=group.Where(n=>!placed.Contains(n)&&n.Neighbors.Any(placed.Contains))
                .Select(n=>(Node:n,Center:Mean(n.Neighbors.Where(placed.Contains)))).ToList();
            for(int i=0;i<wave.Count;i++)
            {
                var (node,center)=wave[i];
                var angle=Math.Abs(center.X)+Math.Abs(center.Y)>15?Math.Atan2(center.Y,center.X):Math.Tau*i/wave.Count-pi/2;
                node.Position=center+new Vector(62*Math.Cos(angle),53*Math.Sin(angle));placed.Add(node);
            }
        }
        var occupied=new List<Rect>();
        var order=group.OrderBy(n=>n==root?0:n.IsPaper?1:n.IsTopic?3:2)
            .ThenByDescending(n=>n.Neighbors.Count).ThenBy(n=>n.Id,StringComparer.Ordinal);
        foreach(var n in order)
        {
            var start=n.Position;
            bool Free(Point p) => !occupied.Any(b=>b.IntersectsWith(Box(n,p)));
            if(!Free(start))
            {
                double best=double.PositiveInfinity;
                for(var ring=1;double.IsInfinity(best);ring++)
                {
                    for(int dx=-ring;dx<=ring;dx++)
                    for(int dy=-ring;dy<=ring;dy++)
                    {
                        if(Math.Max(Math.Abs(dx),Math.Abs(dy))!=ring)continue;
                        double cost=dx*dx+1.5*dy*dy;
                        var p=start+new Vector(dx*28,dy*16);
                        if(cost<best&&Free(p)){best=cost;n.Position=p;}
                    }
                }
            }
            occupied.Add(Box(n,n.Position));
        }
    }

    private Point Center => new(viewport.ActualWidth/2,viewport.ActualHeight/2);
    private void Fit()
    {
        manualCamera=false;
        if (nodes.Count==0||viewport.ActualWidth<4||viewport.ActualHeight<4) return;
        Rect bounds=Rect.Empty;
        foreach(var n in nodes.Values)bounds.Union(Box(n,n.Position));
        bounds.Inflate(9,12);
        var center=!library&&paperId!=null&&nodes.TryGetValue(paperId,out var root)?root.Position:new Point(bounds.X+bounds.Width/2,bounds.Y+bounds.Height/2);
        var width=2*Math.Max(center.X-bounds.Left,bounds.Right-center.X);
        var height=2*Math.Max(center.Y-bounds.Top,bounds.Bottom-center.Y);
        fitZoom=zoom=Math.Min(1.25,Math.Min(viewport.ActualWidth/Math.Max(1,width),viewport.ActualHeight/Math.Max(1,height)));
        translation=new Vector(Center.X-center.X*zoom,Center.Y-center.Y*zoom);SetCamera();
    }

    private void SetCamera() => world.RenderTransform = new MatrixTransform(zoom,0,0,zoom,translation.X,translation.Y);
    private void ZoomBy(double factor,Point pivot)
    {
        if (nodes.Count==0) return;
        manualCamera=true;
        var next=Math.Clamp(zoom*factor,fitZoom*.45,Math.Max(3.5,fitZoom*4));
        translation=new Vector(pivot.X-(pivot.X-translation.X)*next/zoom,pivot.Y-(pivot.Y-translation.Y)*next/zoom);
        zoom=next;SetCamera();
    }

    private void NavigateGraph(object sender, KeyEventArgs e)
    {
        if (Keyboard.Modifiers!=ModifierKeys.None) return;
        if (e.Key==Key.Home) { Fit();e.Handled=true;return; }
        if ((Keyboard.FocusedElement as Button)?.Tag is not Vertex from) return;
        Vector direction=e.Key switch
        {
            Key.Left => new Vector(-1,0), Key.Right => new Vector(1,0),
            Key.Up => new Vector(0,-1), Key.Down => new Vector(0,1), _ => new Vector()
        };
        if(direction.LengthSquared==0)return;
        var next=nodes.Values.Where(n=>n!=from).Select(n=>(Node:n,Delta:n.Position-from.Position))
            .Select(v=>(v.Node,Along:Vector.Multiply(direction,v.Delta),Distance:v.Delta.Length))
            .Where(v=>v.Along>v.Distance*.20)
            .OrderBy(v=>v.Distance*Math.Pow(v.Distance/v.Along,2)).FirstOrDefault();
        e.Handled=true;
        if(next.Node==null)return;
        next.Node.Button.Focus();
        var p=next.Node.Position*new Matrix(zoom,0,0,zoom,translation.X,translation.Y);
        if(p.X<15||p.X>viewport.ActualWidth-15||p.Y<15||p.Y>viewport.ActualHeight-28)
        {translation+=Center-p;manualCamera=true;SetCamera();}
    }

    private void DrawPositions()
    {
        foreach(var n in nodes.Values)
        {
            Canvas.SetLeft(n.Button,n.Position.X-n.Width/2);Canvas.SetTop(n.Button,n.Position.Y-n.Radius);
        }
        foreach(var edge in links)
        {
            var from=edge.From.Position;var to=edge.To.Position;
            edge.Line.X1=from.X;edge.Line.Y1=from.Y;edge.Line.X2=to.X;edge.Line.Y2=to.Y;
        }
    }

    private void PointerDown(object sender,MouseButtonEventArgs e)
    {
        if (holding)return;
        DependencyObject? hit=e.OriginalSource as DependencyObject;
        while(hit!=null&&hit!=viewport&&hit is not Button)hit=VisualTreeHelper.GetParent(hit);
        grabbed=(hit as Button)?.Tag as Vertex;
        down=e.GetPosition(viewport);panStart=translation;moved=false;
        holding=viewport.CaptureMouse();
        if (!holding)return;
        if(grabbed!=null)grabbed.Button.Focus();
        e.Handled=true;
    }

    private void PointerMove(object sender,MouseEventArgs e)
    {
        if(!holding)return;
        var delta=e.GetPosition(viewport)-down;
        if(!moved)
        {
            if(Math.Abs(delta.X)<SystemParameters.MinimumHorizontalDragDistance&&Math.Abs(delta.Y)<SystemParameters.MinimumVerticalDragDistance)return;
            moved=true;manualCamera=true;
            if(grabbed!=null)
            {
                var queue=new Queue<Vertex>();
                followers[grabbed]=(grabbed.Position,1);queue.Enqueue(grabbed);
                while(queue.TryDequeue(out var n))
                    foreach(var next in n.Neighbors)
                        if(followers.TryAdd(next,(next.Position,followers[n].Factor*.55)))queue.Enqueue(next);
            }
        }
        if(grabbed==null){translation=panStart+delta;SetCamera();}
        else
        {
            foreach(var (n,start) in followers)n.Position=start.Start+delta*(start.Factor/zoom);
            DrawPositions();
        }
    }

    private void PointerUp(object sender,MouseButtonEventArgs e)
    {
        if(!holding)return;
        var clicked=moved?null:grabbed;
        viewport.ReleaseMouseCapture();
        if(clicked!=null)Choose(clicked);
        e.Handled=true;
    }
}
