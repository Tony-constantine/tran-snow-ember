using System.IO;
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

    private sealed record Question(string Title, string[] MaterialIds);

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
        Padding = new Thickness(8)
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

    public StudyRouteView(Window owner, LibraryStore store)
    {
        this.owner = owner;
        this.store = store;
        routes = LoadRoutes(store);
        BorderThickness = new Thickness(1);
        CornerRadius = new CornerRadius(10);
        SetResourceReference(BorderBrushProperty, "EmberLine");
        SetResourceReference(BackgroundProperty, "EmberSurface");

        var stack = new StackPanel();
        var header = new DockPanel { Margin = new Thickness(6, 4, 6, 4) };
        DockPanel.SetDock(toggle, Dock.Left);
        DockPanel.SetDock(add, Dock.Right);
        add.Margin = new Thickness(5, 0, 0, 0);
        toggle.Margin = new Thickness(0, 0, 5, 0);
        toggle.SetResourceReference(FrameworkElement.StyleProperty, "QuietButton");
        add.SetResourceReference(FrameworkElement.StyleProperty, "ActionButton");
        paperPicker.SetResourceReference(FrameworkElement.StyleProperty, "Choice");
        AutomationProperties.SetName(paperPicker, "学习路线起点论文");
        header.Children.Add(toggle);
        header.Children.Add(add);
        header.Children.Add(paperPicker);
        stack.Children.Add(header);

        var canvas = new Border { BorderThickness = new Thickness(0, 1, 0, 0), Child = flow };
        canvas.SetResourceReference(BorderBrushProperty, "EmberLine");
        flow.SetResourceReference(BackgroundProperty, "EmberBackground");
        AutomationProperties.SetName(flow, "学习路线内容");
        stack.Children.Add(canvas);
        Child = stack;

        toggle.Click += (_, _) =>
        {
            expanded = !expanded;
            RenderRoute();
        };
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

    public void UpdateLibrary(IEnumerable<StudyRecord> source)
    {
        records = source.ToDictionary(record => record.Id, StringComparer.Ordinal);
        papers = records.Values.Where(record => record.Kind == "paper")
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

    private void UpdateVisibility() => Visibility = permitted && paperPicker.SelectedItem != null
        ? Visibility.Visible : Visibility.Collapsed;

    private Question[] Questions(string paperId) => routes.GetValueOrDefault(paperId) ?? [];

    private void RenderRoute()
    {
        if (paperPicker.SelectedItem is not StudyRecord paper) return;
        var questions = Questions(paper.Id);
        toggle.Content = expanded ? "⌄ 学习路线" : "› 学习路线";
        AutomationProperties.SetName(toggle, expanded ? "折叠学习路线" : "展开学习路线");
        ((Border)flow.Parent).Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (!expanded) return;

        var assigned = questions.SelectMany(question => question.MaterialIds).ToHashSet(StringComparer.Ordinal);
        var pending = records.Values.Where(record => !assigned.Contains(record.Id) && record.PaperIds.Contains(paper.Id))
            .OrderBy(record => record.Title, StringComparer.CurrentCultureIgnoreCase).ToArray();

        var layout = new DockPanel();
        var origin = DocumentButton(paper, "EmberPaperTint", "EmberPaper");
        origin.Margin = new Thickness(0, 0, 11, 0);
        origin.VerticalAlignment = VerticalAlignment.Center;
        DockPanel.SetDock(origin, Dock.Left);
        layout.Children.Add(origin);

        var lanes = new StackPanel();
        for (int i = 0; i < questions.Length; i++)
        {
            var index = i;
            var question = questions[i];
            var edit = new Button
            {
                Content = new TextBlock { Text = question.Title, TextWrapping = TextWrapping.Wrap },
                Width = 160, MinHeight = 36, Padding = new Thickness(8, 4, 8, 4),
                HorizontalContentAlignment = HorizontalAlignment.Left,
                ToolTip = "编辑疑问"
            };
            edit.SetResourceReference(StyleProperty, "ActionButton");
            edit.SetResourceReference(BackgroundProperty, "EmberSupportTint");
            edit.Click += (_, _) => EditQuestion(index);
            var materials = question.MaterialIds.Select(id => records.GetValueOrDefault(id)).OfType<StudyRecord>();
            lanes.Children.Add(Lane(edit, materials));
        }
        if (pending.Length > 0)
        {
            var label = new TextBlock { Text = "待归入疑问", Width = 160, VerticalAlignment = VerticalAlignment.Center };
            label.SetResourceReference(TextBlock.ForegroundProperty, "EmberMuted");
            lanes.Children.Add(Lane(label, pending));
        }
        if (lanes.Children.Count == 0)
        {
            var empty = new TextBlock { Text = "还没有关联的疑问或资料", VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(6, 0, 0, 0) };
            empty.SetResourceReference(TextBlock.ForegroundProperty, "EmberMuted");
            lanes.Children.Add(empty);
        }
        layout.Children.Add(lanes);
        flow.Content = layout;
    }

    private FrameworkElement Lane(FrameworkElement question, IEnumerable<StudyRecord> materials)
    {
        var lane = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(0, 2, 0, 2) };
        lane.Children.Add(question);
        var documents = materials.ToArray();
        if (documents.Length > 0)
        {
            var edge = new Border { Width = 12, Height = 1, VerticalAlignment = VerticalAlignment.Center };
            edge.SetResourceReference(BackgroundProperty, "EmberLine");
            lane.Children.Add(edge);
        }
        foreach (var material in documents.Take(VisibleMaterialCount))
        {
            var item = DocumentButton(material, "EmberSurface", "EmberText");
            item.Margin = new Thickness(0, 0, 6, 0);
            lane.Children.Add(item);
        }
        if (documents.Length > VisibleMaterialCount)
        {
            var more = new Button { Content = $"查看另外 {documents.Length - VisibleMaterialCount} 份资料" };
            more.SetResourceReference(StyleProperty, "ActionButton");
            more.Click += (_, _) => OpenMaterialList(documents);
            lane.Children.Add(more);
        }
        return lane;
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
            SelectedIndex = VisibleMaterialCount, BorderThickness = new Thickness(0)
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

    private Button DocumentButton(StudyRecord record, string background, string foreground)
    {
        var title = new TextBlock { Text = record.Title, Width = 145, TextTrimming = TextTrimming.CharacterEllipsis };
        var button = new Button { Content = title, ToolTip = record.Title, Padding = new Thickness(8, 5, 8, 5), MinHeight = 36 };
        button.SetResourceReference(StyleProperty, "ActionButton");
        button.SetResourceReference(BackgroundProperty, background);
        button.SetResourceReference(Control.ForegroundProperty, foreground);
        AutomationProperties.SetName(button, record.Title);
        button.Click += (_, _) => MaterialSelected?.Invoke(record);
        return button;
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
                if (MessageBox.Show(dialog, "要删除这条疑问吗？", "删除疑问", MessageBoxButton.YesNo,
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
