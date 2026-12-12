using System.IO;
using System.Windows.Media;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;

namespace TranSnowEmber;

internal sealed class StudyRouteView : Border
{
    private const string SettingKey = "study_routes";
    private const int VisibleMaterialCount = 8;

    internal sealed record Question(string Title, string[] MaterialIds);

    private sealed class MaterialChoice(StudyRecord record, bool chosen)
    {
        public string Id => record.Id;
        public string Label => string.IsNullOrWhiteSpace(record.Source) ? record.Title : $"{record.Title}  ·  {record.Source}";
        public bool Chosen { get; set; } = chosen;
    }

    private readonly Window owner;
    private readonly LibraryStore store;
    private readonly Button toggle = new() { FontWeight = FontWeights.SemiBold };
    private readonly Button add = new() { Content = "＋ 添加疑问", Padding = new Thickness(8, 3, 8, 3) };
    private readonly ComboBox paperPicker = new() { SelectedValuePath = nameof(StudyRecord.Id), DisplayMemberPath = nameof(StudyRecord.Title) };
    private readonly ScrollViewer flow = new()
    {
        HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
        MaxHeight = 205,
        Focusable = false,
        Padding = new Thickness(0)
    };
    private Dictionary<string, Question[]> routes;
    private Dictionary<string, StudyRecord> records = new(StringComparer.Ordinal);
    private List<StudyRecord> papers = [];
    private string? topic;
    private string? preferredPaper;
    private bool permitted;
    private bool expanded = true;
    private bool applyingScope;

    public event Action<StudyRecord>? MaterialSelected;
    public event Action<bool>? FocusChanged;
    private readonly Button focus = new() { Content = "专注", ToolTip = "专注学习路线" };
    private readonly Button all = new() { Content = "全部资料", ToolTip = "查看全部相关资料" };
    private readonly TextBlock count = new() { Margin = new Thickness(4,0,5,0), FontSize = 11, VerticalAlignment = VerticalAlignment.Center };
    private readonly TextBlock legend = new() { Text = "●  疑问分支     ┄  待归类资料       点击节点阅读 · 点击疑问编辑", FontSize = 11, Margin = new Thickness(2, 6, 0, 10) };
    private StudyRecord[] related = [];
    private bool focused, shortPane;
    private double paneHeight = 650;

    public bool IsFocusedRoute => focused;

    public void ExitFocus()
    {
        if (!focused) return;
        SetFocus(false);
        RenderRoute();
    }

    private void SetFocus(bool value)
    {
        focused = value;
        if (value) expanded = true;
        focus.Content = value ? "退出专注" : "专注";
        focus.ToolTip = value ? "退出路线专注" : "专注学习路线";
        FocusChanged?.Invoke(value);
    }

    public void RefreshColors() => (flow.Content as RouteMap)?.InvalidateVisual();

    public void Fit(double width, double height)
    {
        if (height <= 0 || width <= 0) return;
        paneHeight = height;
        shortPane = height < 420;
        count.Visibility = width >= 620 ? Visibility.Visible : Visibility.Collapsed;
        all.Content = width < 480 ? "全部" : "全部资料";
        add.Content = width < 480 ? "＋" : "＋ 添加疑问";
        add.ToolTip = "添加疑问";
        ApplySpace();
    }

    private void ApplySpace()
    {
        bool show = focused || (expanded && !shortPane);
        toggle.Content = show ? "⌄  学习路线" : "›  学习路线";
        AutomationProperties.SetName(toggle, show ? "折叠学习路线" : "展开学习路线");
        ((Border)flow.Parent).Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        legend.Visibility = show && paneHeight > 380 ? Visibility.Visible : Visibility.Collapsed;
        flow.MaxHeight = Math.Max(65, focused ? paneHeight - (paneHeight > 380 ? 82 : 48) : Math.Min(380, paneHeight - 292));
        flow.Height = focused ? flow.MaxHeight : double.NaN;
        if (flow.Content is RouteMap map) map.MinHeight = focused ? flow.MaxHeight - 22 : 0;
    }

    public StudyRouteView(Window owner, LibraryStore store)
    {
        this.owner = owner;
        this.store = store;
        routes = LoadRoutes(store);
        var stack = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 7) };
        toggle.FontSize = 16;
        toggle.SetResourceReference(Control.ForegroundProperty, "EmberText");
        foreach (var button in new[] { toggle, focus, add, all })
        {
            button.SetResourceReference(StyleProperty, "QuietButton");
            button.Padding = new Thickness(4, 2, 4, 2);
            if (button != toggle) button.FontSize = 12;
            DockPanel.SetDock(button, button == toggle ? Dock.Left : Dock.Right);
            header.Children.Add(button);
        }
        all.SetResourceReference(Control.ForegroundProperty, "EmberSupport");
        count.SetResourceReference(TextBlock.ForegroundProperty, "EmberMuted");
        DockPanel.SetDock(count, Dock.Left);
        header.Children.Add(count);
        paperPicker.SetResourceReference(StyleProperty, "Choice");
        paperPicker.SetResourceReference(Control.BackgroundProperty, "EmberHover");
        paperPicker.SetResourceReference(Control.ForegroundProperty, "EmberText");
        paperPicker.FontSize = 12;
        paperPicker.MaxWidth = 260;
        paperPicker.HorizontalAlignment = HorizontalAlignment.Stretch;
        paperPicker.DisplayMemberPath = "";
        paperPicker.ItemTemplate = (DataTemplate)owner.FindResource("PaperName");
        paperPicker.Margin = new Thickness(3, 0, 6, 0);
        AutomationProperties.SetName(paperPicker, "学习路线起点");
        header.Children.Add(paperPicker);
        stack.Children.Add(header);
        var canvas = new Border { BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(10), Child = flow, Padding = new Thickness(2) };
        canvas.SetResourceReference(BorderBrushProperty, "EmberLine");
        canvas.SetResourceReference(BackgroundProperty, "RouteCanvas");
        AutomationProperties.SetName(flow, "学习路线内容");
        stack.Children.Add(canvas);
        legend.SetResourceReference(TextBlock.ForegroundProperty, "EmberMuted");
        stack.Children.Add(legend);
        Child = stack;
        flow.PreviewMouseWheel += QuietMotion.Wheel;
        flow.ScrollChanged += (_, e) =>
        {
            if (e.OriginalSource == flow && e.ViewportWidthChange != 0 && flow.Content is RouteMap map)
                map.Width = Math.Max(438, e.ViewportWidth);
        };
        toggle.Click += (_, _) =>
        {
            if (focused) SetFocus(false);
            else if (shortPane) SetFocus(true);
            else expanded = !expanded;
            RenderRoute();
        };
        focus.Click += (_, _) => { SetFocus(!focused); RenderRoute(); };
        all.Click += (_, _) => OpenMaterialList(related);
        add.Click += (_, _) => EditQuestion(null);
        paperPicker.SelectionChanged += (_, _) =>
        {
            if (applyingScope) return;
            preferredPaper = paperPicker.SelectedValue as string;
            flow.ScrollToHome();
            RenderRoute();
        };
    }

    private static Dictionary<string, Question[]> LoadRoutes(LibraryStore store)
    {
        var json = store.GetSetting(SettingKey);
        if (json == null) return new(StringComparer.Ordinal);
        try
        {
            var saved = JsonSerializer.Deserialize<Dictionary<string, Question?[]?>>(json);
            if (saved == null) return new(StringComparer.Ordinal);
            return saved.Where(entry => !string.IsNullOrWhiteSpace(entry.Key) && entry.Value != null)
                .ToDictionary(entry => entry.Key, entry => entry.Value!
                    .OfType<Question>().Where(question => !string.IsNullOrWhiteSpace(question.Title))
                    .Select(question => new Question(question.Title, (question.MaterialIds ?? [])
                        .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal).ToArray()))
                    .ToArray(),
                    StringComparer.Ordinal);
        }
        catch (JsonException)
        {
            return new(StringComparer.Ordinal);
        }
    }

    private readonly Dictionary<Button, string> nodes = [];
    private string? reading;

    public void MarkReading(string? id)
    {
        reading = id;
        foreach (var (button, key) in nodes)
        {
            if (key == reading)
            {
                button.SetResourceReference(BackgroundProperty, "EmberSupportTint");
                button.SetResourceReference(BorderBrushProperty, "EmberSupport");
            }
            else
            {
                button.SetResourceReference(BackgroundProperty, "EmberSurface");
                button.SetResourceReference(BorderBrushProperty, "EmberLine");
            }
        }
    }

    public void StartAt(StudyRecord record)
    {
        preferredPaper = record.Id;
        expanded = true;
        UpdateLibrary(store.Records);
        if (shortPane) { SetFocus(true); RenderRoute(); }
        flow.ScrollToHome();
    }

    public void UpdateLibrary(IEnumerable<StudyRecord> source)
    {
        routes = LoadRoutes(store);
        records = source.ToDictionary(record => record.Id, StringComparer.Ordinal);
        papers = records.Values.Where(record => record.Kind == "paper" || routes.ContainsKey(record.Id) || record.Id == preferredPaper)
            .OrderBy(record => record.Title, StringComparer.CurrentCultureIgnoreCase)
            .ThenBy(record => record.Id, StringComparer.Ordinal).ToList();
        UpdateScope();
    }

    public void ShowInScope(bool allowed, string? nextTopic)
    {
        if (permitted == allowed && topic == nextTopic) return;
        permitted = allowed;
        if (topic != nextTopic)
        {
            topic = nextTopic;
            UpdateScope();
        }
        else UpdateVisibility();
    }

    private void UpdateScope()
    {
        var choices = papers;
        if (topic != null)
        {
            bool HasTopic(StudyRecord record) => record.Tags.Contains(topic, StringComparer.OrdinalIgnoreCase);
            var tagged = records.Values.Where(HasTopic).ToArray();
            var taggedIds = tagged.Select(record => record.Id).ToHashSet(StringComparer.Ordinal);
            var relevant = tagged.SelectMany(record => record.PaperIds).ToHashSet(StringComparer.Ordinal);
            choices = papers.Where(paper => HasTopic(paper) || relevant.Contains(paper.Id) ||
                Questions(paper.Id).Any(question => question.MaterialIds.Any(taggedIds.Contains))).ToList();
        }

        applyingScope = true;
        var chosen = choices.FirstOrDefault(paper => paper.Id == preferredPaper)
            ?? choices.FirstOrDefault(paper => routes.ContainsKey(paper.Id))
            ?? choices.FirstOrDefault(paper => paper.Title == "Sequence to Sequence Learning with Neural Networks")
            ?? choices.FirstOrDefault();
        paperPicker.ItemsSource = choices;
        paperPicker.SelectedItem = chosen;
        applyingScope = false;
        UpdateVisibility();
        RenderRoute();
    }

    private void UpdateVisibility()
    {
        Visibility = permitted && paperPicker.SelectedItem != null ? Visibility.Visible : Visibility.Collapsed;
        if (focused && Visibility != Visibility.Visible) SetFocus(false);
    }

    private Question[] Questions(string paperId) => routes.GetValueOrDefault(paperId) ?? [];

    public HashSet<string> SearchQuestions(string[] words)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (words.Length == 0) return ids;
        foreach (var (root, questions) in routes)
            foreach (var q in questions)
                if (words.All(w => q.Title.Contains(w, StringComparison.OrdinalIgnoreCase)))
                {
                    ids.Add(root);
                    ids.UnionWith(q.MaterialIds);
                }
        return ids;
    }

    public void OpenMatches(string[] words, HashSet<string> visible, Action<StudyRecord> navigate)
    {
        var options = new List<(StudyRecord Root,int Index,string Label)>();
        foreach (var (id,questions) in routes)
        {
            if (!records.TryGetValue(id,out var root)) continue;
            for (var i=0; i<questions.Length; i++)
            {
                var q=questions[i];
                if ((visible.Contains(id)||q.MaterialIds.Any(visible.Contains)) &&
                    words.All(w=>q.Title.Contains(w,StringComparison.OrdinalIgnoreCase)))
                    options.Add((root,i,$"{q.Title}  ·  {root.Title}"));
            }
        }
        if (options.Count==0) return;
        var picker = new QuestionPicker(owner,options.Select(o=>o.Label));
        if (picker.ShowDialog()!=true) return;
        var chosen = options[picker.Index];
        navigate(chosen.Root);
        EditQuestion(chosen.Index);
    }

    private sealed class QuestionPicker : WorkspaceWindow
    {
        public int Index { get; private set; }
        public QuestionPicker(Window owner, IEnumerable<string> labels) : base("匹配的疑问",owner)
        {
            int index = 0;
            foreach(var label in labels)
            {
                int choice = index++;
                var button = new Button { Content=new TextBlock {Text=label,TextWrapping=TextWrapping.Wrap},
                    Style=(Style)owner.FindResource("RailButton") };
                button.Click+=(_,_)=>{ Index=choice; DialogResult=true; };
                Body.Children.Add(button);
            }
        }
    }

    private void RenderRoute()
    {
        if (paperPicker.SelectedItem is not StudyRecord paper)
        {
            nodes.Clear();
            flow.Content = null;
            related = [];
            return;
        }
        var questions = Questions(paper.Id);
        ApplySpace();
        paperPicker.ToolTip = paper.Title;
        var assigned = questions.SelectMany(q => q.MaterialIds).ToHashSet(StringComparer.Ordinal);
        related = records.Values.Where(r => r.Id != paper.Id && (assigned.Contains(r.Id) || r.PaperIds.Contains(paper.Id)))
            .OrderBy(r => r.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();
        var pending = related.Where(r => !assigned.Contains(r.Id)).ToArray();
        count.Text = $"{questions.Length} 个疑问 · {related.Length} 份资料";
        all.IsEnabled = related.Length > 0;
        var map = new RouteMap { MinHeight = focused ? flow.MaxHeight - 22 : 0, Width = Math.Max(438, flow.ViewportWidth) };
        var originLabel = paper.Kind == "paper" ? "起点论文" : "起点资料";
        var root = Node(originLabel, paper.Title, paper.Kind == "web" ? "↗" : "▤", "EmberPaper", true);
        nodes.Clear();
        nodes.Add(root, paper.Id);
        root.Click += (_, _) => MaterialSelected?.Invoke(paper);
        map.Start(root, originLabel);
        for (int i = 0; i < questions.Length; i++)
        {
            int index = i;
            var q = questions[i];
            string color = $"Route{i % 4}";
            var edit = Node($"疑问 {i+1:00}", q.Title, "?", color);
            edit.ToolTip = $"编辑疑问：{q.Title}";
            edit.Click += (_, _) => EditQuestion(index);
            var docs = q.MaterialIds.Select(id => records.GetValueOrDefault(id)).OfType<StudyRecord>().ToArray();
            var items = new List<Button>();
            foreach (var doc in docs.Take(VisibleMaterialCount))
            {
                var button = Node(doc.Source, doc.Title, doc.Kind switch { "ai" => "✦", "note" => "≡", "paper" => "▤", _ => "↗" },
                    doc.Kind switch { "ai" => "EmberSuccess", "paper" => "EmberPaper", _ => "EmberSupport" });
                button.Click += (_, _) => MaterialSelected?.Invoke(doc);
                nodes.Add(button, doc.Id);
                items.Add(button);
            }
            if (docs.Length > VisibleMaterialCount)
            {
                var more = Node("关联资料", $"查看全部 {docs.Length} 份资料", "…", color);
                more.Click += (_, _) => OpenMaterialList(docs);
                items.Add(more);
            }
            map.AddLane(edit, items, color);
        }
        if (pending.Length > 0)
        {
            var label = Node("尚未分组", "待归入疑问", "≡", "EmberMuted");
            label.Click += (_, _) => EditQuestion(null);
            var list = Node("查看全部，继续整理", $"{pending.Length} 份相关资料", "→", "EmberMuted");
            list.Click += (_, _) => OpenMaterialList(pending);
            map.AddLane(label, [list], "EmberMuted", true);
        }
        MarkReading(reading);
        map.Finish();
        map.Spread(focused);
        flow.Content = map;
        QuietMotion.Enter(flow);
    }

    private static Button Node(string caption, string title, string mark, string color, bool root = false)
    {
        var panel = new Grid();
        panel.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        panel.ColumnDefinitions.Add(new ColumnDefinition());
        var glyph = new TextBlock { Text = mark, FontSize = 14, FontWeight = FontWeights.SemiBold,
            VerticalAlignment = VerticalAlignment.Center, HorizontalAlignment = HorizontalAlignment.Center };
        glyph.SetResourceReference(TextBlock.ForegroundProperty, color);
        var badge = new Grid { Width = 28, Height = 28, MinWidth = 28, MinHeight = 28,
            VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(0,0,6,0) };
        var tint = new Border { CornerRadius = new CornerRadius(mark == "?" ? 14 : 8), Opacity = .14 };
        tint.SetResourceReference(BackgroundProperty, color);
        badge.Children.Add(tint);
        badge.Children.Add(glyph);
        panel.Children.Add(badge);
        var copy = new StackPanel { VerticalAlignment = VerticalAlignment.Center };
        var small = new TextBlock { Text = caption, FontSize = 10.5, TextTrimming = TextTrimming.CharacterEllipsis };
        small.SetResourceReference(TextBlock.ForegroundProperty, mark == "?" ? color : "EmberMuted");
        copy.Children.Add(small);
        copy.Children.Add(new TextBlock { Text = title, FontSize = root ? 13 : 12, FontWeight = FontWeights.SemiBold,
            TextWrapping = TextWrapping.Wrap, TextTrimming = TextTrimming.CharacterEllipsis, LineHeight = 18, LineStackingStrategy = LineStackingStrategy.BlockLineHeight, MaxHeight = 36 });
        Grid.SetColumn(copy, 1);
        panel.Children.Add(copy);
        var button = new Button { Content = panel, ToolTip = title, MinHeight = 62, Padding = new Thickness(6, 4, 6, 4),
            HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalAlignment = VerticalAlignment.Center };
        button.SetResourceReference(StyleProperty, "QuietButton");
        button.SetResourceReference(Control.ForegroundProperty, "EmberText");
        button.SetResourceReference(BackgroundProperty, "EmberSurface");
        button.SetResourceReference(BorderBrushProperty, "EmberLine");
        AutomationProperties.SetName(button, title);
        return button;
    }

    private void OpenMaterialList(IReadOnlyList<StudyRecord> documents)
    {
        var dialog = new Window
        {
            Owner = owner, Title = "相关资料", ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 490, Height = 420, MinWidth = 340, MinHeight = 290,
            FontFamily = owner.FontFamily
        };
        dialog.SetResourceReference(BackgroundProperty, "EmberSurface");
        dialog.SetResourceReference(Control.ForegroundProperty, "EmberText");
        var list = new ListBox
        {
            ItemsSource = documents, DisplayMemberPath = nameof(StudyRecord.Title),
            SelectedIndex = 0, BorderThickness = new Thickness(0)
        };
        list.SetResourceReference(Control.BackgroundProperty, "EmberSurface");
        list.SetResourceReference(Control.ForegroundProperty, "EmberText");
        list.SetResourceReference(ItemsControl.ItemContainerStyleProperty, "RecordContainer");
        VirtualizingPanel.SetVirtualizationMode(list, VirtualizationMode.Recycling);
        ScrollViewer.SetHorizontalScrollBarVisibility(list, ScrollBarVisibility.Disabled);
        AutomationProperties.SetName(list, "路线相关资料");
        StudyRecord? chosen = null;
        void Confirm()
        {
            if (list.SelectedItem is not StudyRecord record) return;
            chosen = record;
            dialog.DialogResult = true;
        }
        list.MouseDoubleClick += (_, _) => Confirm();
        list.KeyDown += (_, e) =>
        {
            if (e.Key != Key.Enter) return;
            Confirm();
            e.Handled = true;
        };
        var open = new Button
        {
            Content = "查看详情", IsDefault = true, Style = (Style)owner.FindResource("PrimaryButton"),
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 9, 0, 0)
        };
        open.Click += (_, _) => Confirm();
        var panel = new DockPanel { Margin = new Thickness(12) };
        DockPanel.SetDock(open, Dock.Bottom);
        panel.Children.Add(open);
        panel.Children.Add(list);
        dialog.Content = panel;
        dialog.Loaded += (_, _) => { list.ScrollIntoView(list.SelectedItem); list.Focus(); };
        if (dialog.ShowDialog() == true && chosen != null) MaterialSelected?.Invoke(chosen);
    }

    private void EditQuestion(int? index)
    {
        if (paperPicker.SelectedItem is not StudyRecord paper) return;
        var questions = Questions(paper.Id);
        var previous = index is int current ? questions[current] : null;
        var selected = previous?.MaterialIds.ToHashSet(StringComparer.Ordinal) ?? new HashSet<string>(StringComparer.Ordinal);
        var options = records.Values.Where(record => record.Id != paper.Id)
            .OrderByDescending(record => record.PaperIds.Contains(paper.Id))
            .ThenBy(record => record.Title, StringComparer.CurrentCultureIgnoreCase)
            .Select(record => new MaterialChoice(record, selected.Contains(record.Id))).ToArray();
        var candidates = CollectionViewSource.GetDefaultView(options);
        var dialog = new Window
        {
            Owner = owner, Title = previous == null ? "添加疑问" : "编辑疑问", ShowInTaskbar = false,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Width = 500, Height = 475, MinWidth = 345, MinHeight = 310,
            FontFamily = owner.FontFamily
        };
        dialog.SetResourceReference(BackgroundProperty, "EmberSurface");
        dialog.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "EmberText");

        var title = new TextBox { Text = previous?.Title ?? "", Margin = new Thickness(0, 4, 0, 11) };
        var filter = new TextBox { Margin = new Thickness(0, 4, 0, 4) };
        title.Style = (Style)owner.FindResource("Entry");
        filter.Style = title.Style;
        AutomationProperties.SetName(title, "疑问");
        AutomationProperties.SetName(filter, "筛选相关资料");
        filter.TextChanged += (_, _) =>
        {
            var query = filter.Text.Trim();
            candidates.Filter = query.Length == 0 ? null : item =>
                item is MaterialChoice choice && choice.Label.Contains(query, StringComparison.OrdinalIgnoreCase);
        };

        var picks = new ListBox { ItemsSource = candidates, Margin = new Thickness(0, 3, 0, 0) };
        picks.SetResourceReference(System.Windows.Controls.Control.BackgroundProperty, "EmberBackground");
        picks.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "EmberText");
        picks.SetResourceReference(System.Windows.Controls.Control.BorderBrushProperty, "EmberLine");
        ScrollViewer.SetHorizontalScrollBarVisibility(picks, ScrollBarVisibility.Disabled);
        VirtualizingPanel.SetVirtualizationMode(picks, VirtualizationMode.Recycling);
        AutomationProperties.SetName(picks, "相关资料");
        var check = new FrameworkElementFactory(typeof(CheckBox));
        check.SetBinding(CheckBox.IsCheckedProperty, new Binding(nameof(MaterialChoice.Chosen)) { Mode = BindingMode.TwoWay, UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged });
        check.SetValue(CheckBox.PaddingProperty, new Thickness(5));
        check.SetResourceReference(CheckBox.ForegroundProperty, "EmberText");
        var label = new FrameworkElementFactory(typeof(TextBlock));
        label.SetBinding(TextBlock.TextProperty, new Binding(nameof(MaterialChoice.Label)));
        label.SetBinding(FrameworkElement.ToolTipProperty, new Binding(nameof(MaterialChoice.Label)));
        label.SetValue(TextBlock.TextWrappingProperty, TextWrapping.Wrap);
        check.AppendChild(label);
        picks.ItemTemplate = new DataTemplate { VisualTree = check };

        var content = new DockPanel { Margin = new Thickness(15) };
        var header = new StackPanel();
        header.Children.Add(new TextBlock { Text = "疑问", FontWeight = FontWeights.SemiBold });
        header.Children.Add(title);
        header.Children.Add(new TextBlock { Text = "筛选并勾选相关资料", FontWeight = FontWeights.SemiBold });
        header.Children.Add(filter);
        DockPanel.SetDock(header, Dock.Top);
        content.Children.Add(header);

        var footer = new DockPanel { LastChildFill = false, Margin = new Thickness(0, 12, 0, 0) };
        var actions = new StackPanel { Orientation = Orientation.Horizontal };
        var cancel = new Button { Content = "取消", IsCancel = true, Style = (Style)owner.FindResource("ActionButton") };
        var save = new Button
        {
            Content = "保存疑问", IsDefault = true, Style = (Style)owner.FindResource("PrimaryButton"),
            Margin = new Thickness(6, 0, 0, 0)
        };
        save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(title.Text))
            {
                MessageBox.Show(dialog, "请填写疑问。", "学习路线", MessageBoxButton.OK, MessageBoxImage.Information);
                title.Focus();
                return;
            }
            var updated = questions.ToList();
            var next = new Question(title.Text.Trim(), options.Where(option => option.Chosen).Select(option => option.Id).ToArray());
            if (index is int position) updated[position] = next;
            else updated.Add(next);
            if (!StoreQuestions(dialog, paper.Id, updated.ToArray())) return;
            expanded = true;
            if (shortPane) SetFocus(true);
            RenderRoute();
            dialog.DialogResult = true;
        };
        actions.Children.Add(cancel);
        actions.Children.Add(save);
        DockPanel.SetDock(actions, Dock.Right);
        footer.Children.Add(actions);
        if (index is int removeAt)
        {
            var remove = new Button { Content = "删除疑问", Style = (Style)owner.FindResource("QuietButton") };
            remove.SetResourceReference(System.Windows.Controls.Control.ForegroundProperty, "EmberDanger");
            remove.Click += (_, _) =>
            {
                if (MessageBox.Show(dialog, "要删除这条疑问吗？关联资料将保留。", "删除疑问", MessageBoxButton.YesNo,
                        MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                var updated = questions.Where((_, position) => position != removeAt).ToArray();
                if (!StoreQuestions(dialog, paper.Id, updated)) return;
                RenderRoute();
                dialog.DialogResult = true;
            };
            footer.Children.Add(remove);
        }

        DockPanel.SetDock(footer, Dock.Bottom);
        content.Children.Add(footer);
        content.Children.Add(picks);
        dialog.Content = content;
        dialog.Loaded += (_, _) => title.Focus();
        dialog.ShowDialog();
    }

    private bool StoreQuestions(Window dialog, string paperId, Question[] questions)
    {
        var next = new Dictionary<string, Question[]>(routes, StringComparer.Ordinal);
        if (questions.Length == 0) next.Remove(paperId);
        else next[paperId] = questions;
        try
        {
            store.SetSetting(SettingKey, JsonSerializer.Serialize(next));
            routes = next;
            return true;
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException)
        {
            MessageBox.Show(dialog, error.Message, "未能保存学习路线", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }
}
