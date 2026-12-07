using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace TranSnowEmber;

public partial class MainWindow : Window
{
    private readonly LibraryStore store;
    private readonly KnowledgeGraphView graph;
    private readonly Style buttonStyle;
    private readonly Style entryStyle;
    private readonly DispatcherTimer searchTimer;
    private readonly Dictionary<string, StudyRecord> papers = new(StringComparer.Ordinal);
    private bool priorityOnly;
    private bool topicIndex;
    private bool graphVisible;
    private bool followGraphPaper;
    private bool refreshPending;
    private bool updating;
    private bool ready;
    private bool cards;
    private bool detailClosed;
    private GridLength detailWidth = new(1, GridUnitType.Star);
    private TopicRow[] topicRows = [];
    private string? topic;
    private Window? reader;
    private ContentControl? readerContent;
    private RecordRow? selected;

    public event Action? CardRequested;
    public event Action? OrbRequested;
    public event Action? WorkspaceSettingsRequested;

    public MainWindow(LibraryStore store)
    {
        this.store = store;
        WorkspaceTheme.SetDark(store.GetSetting("theme") == "dark");
        InitializeComponent();
        graph = new KnowledgeGraphView();
        GraphPane.Child = graph;
        graph.RecordSelected += GraphSelected;
        buttonStyle = (Style)FindResource("ActionButton");
        entryStyle = (Style)FindResource("Entry");
        searchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(125) };
        searchTimer.Tick += (_, _) =>
        {
            searchTimer.Stop();
            Refresh();
        };
        PopupMode.SelectedIndex = store.GetSetting("detail_mode") == "popup" ? 1 : 0;
        store.Records.CollectionChanged += RecordsChanged;
        WorkspaceTheme.Changed += ThemeChanged;
        SizeChanged += (_, _) => RailColumn.Width = new GridLength(ActualWidth < 990 ? 164 : 212);
        Closed += (_, _) =>
        {
            ready = false;
            searchTimer.Stop();
            WorkspaceTheme.Changed -= ThemeChanged;
            store.Records.CollectionChanged -= RecordsChanged;
        };
        ready = true;
        ReadLibraryIndex();
        ThemeChanged();
    }

    public sealed class RecordRow
    {
        public RecordRow(StudyRecord record, IReadOnlyList<StudyRecord> relatedPapers)
        {
            Record = record;
            RelatedPapers = relatedPapers;
        }

        public StudyRecord Record { get; }
        public IReadOnlyList<StudyRecord> RelatedPapers { get; }
        public Visibility RelatedVisibility => RelatedPapers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        public string Title => Record.Title;
        public override string ToString() => Title;
        public IReadOnlyList<string> Tags => Record.Tags;
        public string Summary => string.IsNullOrWhiteSpace(Record.Summary) ? "尚未填写总结" : Record.Summary;
        private string KindLabel => Record.Kind switch { "paper" => "论文", "ai" => "AI 对话", "note" => "笔记", _ => "网页" };
        private string Provenance => string.IsNullOrWhiteSpace(Record.Source) || Record.Source == KindLabel
            ? KindLabel : $"{Record.Source} · {KindLabel}";
        public string Metadata => $"{Provenance}   {Record.Created.ToLocalTime():yyyy 年 M 月 d 日 HH:mm}";
        public string Subtitle => string.Join("  ·  ", new[] { Provenance,
            string.Join(" / ", Record.Tags.Take(2)), Record.Created.ToLocalTime().ToString("yyyy-MM-dd") }
            .Where(value => !string.IsNullOrWhiteSpace(value)));
        public string Mark => Record.Kind switch
        {
            "paper" => "论", "ai" => "AI", "note" => "记",
            _ when Record.Source.Contains("知乎") => "知",
            _ when Record.Source.Contains("CSDN", StringComparison.OrdinalIgnoreCase) => "C",
            _ => "↗"
        };
        public Brush Tile => WorkspaceTheme.Brush(Record.Kind switch
        {
            "paper" => "EmberPaperTint", "ai" => "EmberSuccessTint", _ => "EmberSupportTint"
        });
        public Brush Ink => WorkspaceTheme.Brush(Record.Kind switch
        {
            "paper" => "EmberPaper", "ai" => "EmberSuccess", _ => "EmberSupport"
        });
        public string Star => Record.ReviewFirst ? "★" : "☆";
        public Brush StarInk => WorkspaceTheme.Brush(Record.ReviewFirst ? "EmberWarning" : "EmberMuted");
        public string StarLabel => Record.ReviewFirst ? "取消复习优先" : "设为复习优先";
        public Visibility OriginalVisibility => IsWebUrl(Record.Url) ? Visibility.Visible : Visibility.Collapsed;
    }

    public sealed record TopicRow(string Name, int Count)
    {
        public string Caption => $"{Count} 条记录";
    }

    private static bool IsWebUrl(string url) => Uri.TryCreate(url, UriKind.Absolute, out var parsed)
        && (parsed.Scheme == Uri.UriSchemeHttp || parsed.Scheme == Uri.UriSchemeHttps);

    private static string Normalize(string value) => value.Normalize(NormalizationForm.FormKC);
    private static bool Contains(string field, string term) => Normalize(field).Contains(term, StringComparison.OrdinalIgnoreCase);

    private RecordRow NewRow(StudyRecord record) => new(record, record.PaperIds
        .Select(id => papers.GetValueOrDefault(id)).OfType<StudyRecord>().ToArray());

    private bool PopupPreferred => PopupMode.SelectedIndex == 1;

    private void ReadLibraryIndex()
    {
        papers.Clear();
        foreach (var record in store.Records)
            if (record.Kind == "paper") papers.Add(record.Id, record);

        topicRows = store.Records.SelectMany(record => record.Tags.Distinct(StringComparer.OrdinalIgnoreCase))
            .GroupBy(tag => tag, StringComparer.OrdinalIgnoreCase)
            .Select(group => new TopicRow(group.Key, group.Count()))
            .OrderByDescending(entry => entry.Count)
            .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        LibraryCount.Text = store.Records.Count.ToString(CultureInfo.CurrentCulture);
        TopicCount.Text = topicRows.Length.ToString(CultureInfo.CurrentCulture);
        PriorityCount.Text = store.Records.Count(record => record.ReviewFirst).ToString(CultureInfo.CurrentCulture);
        RedrawTopics();
    }

    private void Refresh(string? desiredId = null)
    {
        if (!ready || updating) return;
        updating = true;
        try
        {
            searchTimer.Stop();
            var preserve = desiredId ?? selected?.Record.Id;
            var words = Normalize(Search.Text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var filtered = words.Length > 0 || KindFilter.SelectedIndex > 0;
            CollectionPane.Visibility = !topicIndex && !graphVisible ? Visibility.Visible : Visibility.Collapsed;
            GraphPane.Visibility = !topicIndex && graphVisible ? Visibility.Visible : Visibility.Collapsed;
            TopicIndex.Visibility = topicIndex ? Visibility.Visible : Visibility.Collapsed;
            ((FrameworkElement)ViewTabs.Parent).Visibility = topicIndex ? Visibility.Collapsed : Visibility.Visible;
            PopupMode.Visibility = topicIndex ? Visibility.Collapsed : Visibility.Visible;
            SectionTitle.Text = topic ?? (topicIndex ? "知识点索引" : priorityOnly ? "复习优先" : "学习记录库");
            SectionTitle.ToolTip = SectionTitle.Text;
            SearchHint.Text = topicIndex ? "搜索知识点" : topic != null ? "搜索相关资料" : "搜索学习记录";
            AutomationProperties.SetName(Search, SearchHint.Text);
            UpdateSearchControls();
            Highlight(LibraryNav, !topicIndex && !priorityOnly && topic == null);
            Highlight(TopicNav, topicIndex);
            Highlight(PriorityNav, priorityOnly);
            Highlight(ListMode, !graphVisible);
            Highlight(GraphMode, graphVisible);
            Highlight(RowsMode, !cards);
            Highlight(CardsMode, cards);
            foreach (Button button in TopicItems.Children) Highlight(button, string.Equals((string)button.Tag, topic, StringComparison.OrdinalIgnoreCase));
            ApplyDetailLayout();

            if (topicIndex)
            {
                var matching = topicRows.Where(entry => words.All(word => Contains(entry.Name, word))).ToArray();
                TopicList.ItemsSource = matching;
                EmptyTopics.Visibility = matching.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                SetDetail(null);
                return;
            }

            string? kind = KindFilter.SelectedIndex switch { 1 => "web", 2 => "paper", 3 => "ai", 4 => "note", _ => null };
            var records = store.Records.Where(record =>
                (!priorityOnly || record.ReviewFirst) &&
                (topic == null || record.Tags.Contains(topic, StringComparer.OrdinalIgnoreCase)) &&
                (kind == null || record.Kind == kind) &&
                words.All(word => Contains(record.Title, word) || Contains(record.Summary, word)
                    || Contains(record.Source, word) || Contains(record.Url, word)
                    || record.Tags.Any(tag => Contains(tag, word))));

            var prioritized = records.OrderByDescending(record => record.ReviewFirst);
            var ordered = RecordSort.SelectedIndex switch
            {
                1 => prioritized.ThenBy(record => record.Created),
                2 => prioritized.ThenBy(record => record.Title, StringComparer.CurrentCultureIgnoreCase),
                _ => prioritized.ThenByDescending(record => record.Created)
            };
            var matches = ordered.ThenBy(record => record.Id, StringComparer.Ordinal).ToArray();
            var rows = matches.Select(NewRow).ToArray();
            RecordsList.ItemsSource = rows;
            RecordsList.SelectedItem = rows.FirstOrDefault(row => row.Record.Id == preserve) ?? rows.FirstOrDefault();
            SetDetail(RecordsList.SelectedItem as RecordRow);
            if (graphVisible)
            {
                var anchors = matches.SelectMany(record => record.PaperIds)
                    .Distinct(StringComparer.Ordinal).Select(id => papers.GetValueOrDefault(id)).OfType<StudyRecord>();
                graph.SetRecords(matches.Concat(anchors));
                graph.SelectRecord(selected?.Record, followGraphPaper);
                if (graph.CurrentRecord is StudyRecord active && active.Id != selected?.Record.Id)
                    SetDetail(NewRow(active));
                followGraphPaper = false;
            }
            CollectionCount.Text = filtered ? $"{rows.Length} 条匹配记录" : "";
            CollectionCount.Visibility = filtered ? Visibility.Visible : Visibility.Collapsed;
            EmptyList.Text = rows.Length != 0 ? "" : filtered ? "没有匹配的记录" :
                priorityOnly ? "点亮记录的星标，复习时可在这里找到。" : "暂无学习记录";
        }
        finally
        {
            updating = false;
        }
    }

    private void RedrawTopics()
    {
        var tags = topicRows.Take(6).Select(entry => entry.Name).ToArray();
        if (TopicItems.Children.OfType<Button>().Select(button => (string)button.Tag).SequenceEqual(tags)) return;

        TopicItems.Children.Clear();
        foreach (var name in tags)
        {
            var label = new TextBlock { Text = "•  " + name, TextTrimming = TextTrimming.CharacterEllipsis };
            var button = new Button { Content = label, Tag = name, Style = (Style)FindResource("RailButton"), ToolTip = name };
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => Navigate(name, false, false);
            TopicItems.Children.Add(button);
        }
    }

    private static void Highlight(Button button, bool active)
    {
        if (active)
        {
            button.SetResourceReference(BackgroundProperty, "EmberSelected");
            button.SetResourceReference(ForegroundProperty, "EmberSupport");
        }
        else
        {
            button.ClearValue(BackgroundProperty);
            button.ClearValue(ForegroundProperty);
        }
        button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void SetDetail(RecordRow? row)
    {
        selected = row;
        DetailBody.Content = row;
        DetailBody.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        EmptyDetail.Visibility = row == null ? Visibility.Visible : Visibility.Collapsed;
        if (readerContent != null) readerContent.Content = row;
    }

    private void Navigate(string? nextTopic, bool priority, bool index)
    {
        updating = true;
        topic = nextTopic;
        priorityOnly = priority;
        topicIndex = index;
        graphVisible = false;
        detailClosed = false;
        Search.Clear();
        KindFilter.SelectedIndex = 0;
        RecordSort.SelectedIndex = 0;
        updating = false;
        Refresh();
    }

    public void RevealRecord(StudyRecord record)
    {
        if (!IsVisible) Show();
        if (WindowState == WindowState.Minimized) WindowState = WindowState.Normal;
        Activate();
        Navigate(null, false, false);
        Refresh(record.Id);
        if (RecordsList.SelectedItem != null) RecordsList.ScrollIntoView(RecordsList.SelectedItem);
        if (PopupPreferred) ShowPopup();
    }

    private void RecordsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (refreshPending) return;
        refreshPending = true;
        Dispatcher.BeginInvoke(DispatcherPriority.DataBind, new Action(() =>
        {
            refreshPending = false;
            if (!ready) return;
            ReadLibraryIndex();
            Refresh();
        }));
    }

    private void SwitchView(bool useGraph)
    {
        followGraphPaper = useGraph && !graphVisible;
        graphVisible = useGraph;
        Refresh();
    }

    private void GraphSelected(StudyRecord record)
    {
        var row = RecordsList.Items.OfType<RecordRow>().FirstOrDefault(item => item.Record.Id == record.Id);
        if (row != null) RecordsList.SelectedItem = row;
        SetDetail(row ?? NewRow(record));
        ReopenDetail();
        if (PopupPreferred) ShowPopup();
    }

    private void ShowPopup()
    {
        if (selected == null) return;
        if (reader == null)
        {
            readerContent = new ContentControl
            {
                ContentTemplate = (DataTemplate)FindResource("DetailTemplate"),
                HorizontalContentAlignment = HorizontalAlignment.Stretch,
                VerticalContentAlignment = VerticalAlignment.Stretch
            };
            reader = new Window
            {
                Title = "资料详情 · 雪烬", Owner = this, Width = 475, Height = 500, MinWidth = 320,
                MinHeight = 245, WindowStartupLocation = WindowStartupLocation.CenterOwner, ShowInTaskbar = false,
                FontFamily = FontFamily, Content = readerContent
            };
            reader.SetResourceReference(BackgroundProperty, "EmberSurface");
            reader.SetResourceReference(ForegroundProperty, "EmberText");
            AutomationProperties.SetName(reader, reader.Title);
            reader.KeyDown += (_, e) => { if (e.Key == Key.Escape) reader?.Close(); };
            reader.Closed += (_, _) => { reader = null; readerContent = null; };
        }
        readerContent!.Content = selected;
        reader.Show();
        reader.Activate();
    }

    private void ApplyDetailLayout()
    {
        bool show = !topicIndex && !PopupPreferred && !detailClosed;
        DetailColumn.MinWidth = show ? 235 : 0;
        DetailColumn.Width = show ? detailWidth : new GridLength(0);
        Divider.Width = new GridLength(show ? 7 : 0);
        DetailBorder.Visibility = DetailSplitter.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ReopenDetail()
    {
        if (!detailClosed) return;
        detailClosed = false;
        ApplyDetailLayout();
    }

    private void Preference_Changed(object sender, SelectionChangedEventArgs e)
    {
        if (!ready || updating) return;
        if (!SaveSetting("detail_mode", PopupPreferred ? "popup" : "inline"))
        {
            updating = true;
            PopupMode.SelectedIndex = PopupPreferred ? 0 : 1;
            updating = false;
            return;
        }

        if (!PopupPreferred) reader?.Close();
        detailClosed = false;
        ApplyDetailLayout();
    }

    private bool SaveSetting(string key, string value)
    {
        try
        {
            store.SetSetting(key, value);
            return true;
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "未能保存设置", MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
    }

    private void Theme_Click(object sender, RoutedEventArgs e)
    {
        bool next = !WorkspaceTheme.IsDark;
        if (SaveSetting("theme", next ? "dark" : "light")) WorkspaceTheme.SetDark(next);
    }

    private void ThemeChanged()
    {
        var action = WorkspaceTheme.IsDark ? "切换浅色" : "切换深色";
        ThemeToggle.Content = WorkspaceTheme.IsDark ? "浅色" : "深色";
        ThemeToggle.ToolTip = action;
        AutomationProperties.SetName(ThemeToggle, action);
        Refresh();
    }

    private void Splitter_Changed(object sender, DragCompletedEventArgs e) => detailWidth = DetailColumn.Width;
    private void CloseDetail_Click(object sender, RoutedEventArgs e)
    {
        detailClosed = true;
        ApplyDetailLayout();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape && Search.IsKeyboardFocusWithin && Search.Text.Length != 0)
        {
            Search.Clear();
            e.Handled = true;
        }
        if (Keyboard.Modifiers != ModifierKeys.Control) return;
        if (e.Key is Key.F or Key.K) { Search.Focus(); Search.SelectAll(); e.Handled = true; }
        if (e.Key == Key.N) { EditRecord(null); e.Handled = true; }
    }

    private void Records_Selected(object sender, SelectionChangedEventArgs e)
    {
        if (updating || !ready) return;
        SetDetail(RecordsList.SelectedItem as RecordRow);
        if (selected != null) ReopenDetail();
    }

    private void Records_Clicked(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(RecordsList, e.OriginalSource as DependencyObject) is not ListBoxItem item) return;
        DependencyObject? hit = e.OriginalSource as DependencyObject;
        while (hit is Visual && hit != item)
        {
            if (hit is ButtonBase) return;
            hit = VisualTreeHelper.GetParent(hit);
        }
        if (PopupPreferred) ShowPopup();
        else ReopenDetail();
    }

    private void Records_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || e.OriginalSource is ButtonBase) return;
        if (PopupPreferred) ShowPopup();
        else ReopenDetail();
        e.Handled = true;
    }

    private void UpdateSearchControls()
    {
        bool empty = Search.Text.Length == 0;
        SearchHint.Visibility = SearchShortcut.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
        ClearSearch.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Search_Changed(object sender, TextChangedEventArgs e)
    {
        if (!ready || updating) return;
        UpdateSearchControls();
        searchTimer.Stop();
        searchTimer.Start();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e) { Search.Clear(); Search.Focus(); }
    private void Projection_Changed(object sender, SelectionChangedEventArgs e) => Refresh();

    private void TopicList_Clicked(object sender, MouseButtonEventArgs e)
    {
        if (ItemsControl.ContainerFromElement(TopicList, e.OriginalSource as DependencyObject) is ListBoxItem { DataContext: TopicRow row })
            Navigate(row.Name, false, false);
    }

    private void TopicList_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || TopicList.SelectedItem is not TopicRow row) return;
        Navigate(row.Name, false, false);
        e.Handled = true;
    }

    private void ChangeCardLayout(bool showCards)
    {
        cards = showCards;
        RecordsList.ItemContainerStyle = (Style)FindResource(showCards ? "CardContainer" : "RecordContainer");
        Highlight(RowsMode, !cards);
        Highlight(CardsMode, cards);
    }

    private void Library_Click(object sender, RoutedEventArgs e) => Navigate(null, false, false);
    private void Topics_Click(object sender, RoutedEventArgs e) => Navigate(null, false, true);
    private void Priority_Click(object sender, RoutedEventArgs e) => Navigate(null, true, false);
    private void List_Click(object sender, RoutedEventArgs e) => SwitchView(false);
    private void Graph_Click(object sender, RoutedEventArgs e) => SwitchView(true);
    private void Rows_Click(object sender, RoutedEventArgs e) => ChangeCardLayout(false);
    private void Cards_Click(object sender, RoutedEventArgs e) => ChangeCardLayout(true);
    private void Card_Click(object sender, RoutedEventArgs e) => CardRequested?.Invoke();
    private void Orb_Click(object sender, RoutedEventArgs e) => OrbRequested?.Invoke();
    private void Settings_Click(object sender, RoutedEventArgs e) => WorkspaceSettingsRequested?.Invoke();
    private void Popup_Click(object sender, RoutedEventArgs e) => ShowPopup();
    private void Add_Click(object sender, RoutedEventArgs e) => EditRecord(null);

    private void RelatedPaper_Click(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement { Tag: StudyRecord paper }) RevealRecord(paper);
    }

    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is RecordRow row) EditRecord(row.Record);
    }
    private void Original_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not RecordRow row || !IsWebUrl(row.Record.Url)) return;
        try { Process.Start(new ProcessStartInfo(row.Record.Url) { UseShellExecute = true }); }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "无法打开原网页", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    private void PriorityFlag_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.Tag is not RecordRow row) return;
        var record = row.Record;
        try
        {
            store.SetReviewFirst(record, !record.ReviewFirst);
            Refresh(record.Id);
        }
        catch (Exception ex)
        {
            MessageBox.Show(this, ex.Message, "未能更新复习优先", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        e.Handled = true;
    }
    private bool Save(StudyRecord record)
    {
        try { store.Save(record); return true; }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "未能保存学习记录", MessageBoxButton.OK, MessageBoxImage.Warning); return false; }
    }
    private static StudyRecord Copy(StudyRecord r) => new() { Id = r.Id, Title = r.Title, Kind = r.Kind, Source = r.Source,
        Url = r.Url, Created = r.Created, Summary = r.Summary, Tags = r.Tags.ToList(), PaperIds = r.PaperIds.ToList(), ReviewFirst = r.ReviewFirst, Revision = r.Revision };

    private void EditRecord(StudyRecord? original)
    {
        var record = original == null ? new StudyRecord { Id = Guid.NewGuid().ToString("N"), Kind = "note", Source = "个人笔记",
            Created = DateTimeOffset.Now, Title = "", Summary = "", Url = "", Tags = topic == null ? new() : new() { topic }, PaperIds = new() } : Copy(original);
        var editor = new Window { Title = (original == null ? "添加学习记录" : "编辑学习记录") + " · 雪烬",
            Owner = reader?.IsActive == true ? reader : this, WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ShowInTaskbar = false, Width = 490, Height = 573, MinWidth = 345, MinHeight = 365,
            FontFamily = FontFamily };
        editor.SetResourceReference(BackgroundProperty, "EmberSurface");
        editor.SetResourceReference(ForegroundProperty, "EmberText");
        var layout = new DockPanel { Margin = new Thickness(17,12,17,13) };
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0,12,0,0) };
        var cancel = new Button { Content = "取消", IsCancel = true, Style = buttonStyle, Margin = new Thickness(0,0,8,0) };
        var save = new Button { Content = "保存", Style = (Style)FindResource("PrimaryButton"), IsDefault = true, MinWidth = 75 };
        var actions = new DockPanel { LastChildFill = false };
        DockPanel.SetDock(footer, Dock.Right);
        actions.Children.Add(footer);
        var deleted = false;
        if (original != null)
        {
            var delete = new Button { Content = "删除记录", Style = (Style)FindResource("QuietButton"),
                Margin = new Thickness(0, 12, 0, 0), Foreground = WorkspaceTheme.Brush("EmberDanger") };
            delete.Click += (_, _) =>
            {
                if (MessageBox.Show(editor, $"确定删除“{original.Title}”？", "删除学习记录",
                        MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
                try
                {
                    store.Delete(original);
                    deleted = true;
                    editor.DialogResult = false;
                }
                catch (Exception ex)
                {
                    MessageBox.Show(editor, ex.Message, "未能删除学习记录", MessageBoxButton.OK, MessageBoxImage.Warning);
                }
            };
            actions.Children.Add(delete);
        }
        DockPanel.SetDock(actions, Dock.Bottom);
        layout.Children.Add(actions);
        var stack = new StackPanel();
        layout.Children.Add(new ScrollViewer { Content = stack, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        TextBox Field(string label, string value, bool multiline = false)
        {
            stack.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0,8,0,4), Foreground = WorkspaceTheme.Brush("EmberMuted") });
            var box = new TextBox { Text = value, Style = entryStyle, MinHeight = multiline ? 92 : 31,
                AcceptsReturn = multiline, TextWrapping = multiline ? TextWrapping.Wrap : TextWrapping.NoWrap,
                VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled };
            System.Windows.Automation.AutomationProperties.SetName(box, label);
            stack.Children.Add(box); return box;
        }
        var title = Field("标题", record.Title);
        var tags = Field("标签（用逗号分隔）", string.Join("，", record.Tags));
        string stamp = record.Created.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var time = Field("收录时间", stamp);
        var summary = Field("内容总结", record.Summary, true);
        var url = Field("原网页链接（可选）", record.Url);
        var classification = new StackPanel { Margin = new Thickness(12,4,0,0) };
        var kindPicker = new ComboBox { ItemsSource = new[] { "自动识别", "论文", "网页", "AI 对话", "个人笔记" },
            SelectedIndex = 0, MinWidth = 115, Style = (Style)FindResource("Choice"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,4,0,4) };
        if (original == null)
        {
            classification.Children.Add(new TextBlock { Text = "资料类型" });
            classification.Children.Add(kindPicker);
        }
        var paperOptions = new List<CheckBox>();
        foreach (var paper in store.Records.Where(r => r.Kind == "paper" && r.Id != record.Id).OrderBy(r => r.Title))
        {
            var box = new CheckBox { Content = new TextBlock { Text = paper.Title, TextWrapping = TextWrapping.Wrap },
                Tag = paper.Id, IsChecked = record.PaperIds.Contains(paper.Id), Foreground = WorkspaceTheme.Brush("EmberText"),
                Margin = new Thickness(0,4,0,2) };
            classification.Children.Add(box); paperOptions.Add(box);
        }
        if (classification.Children.Count > 0)
            stack.Children.Add(new Expander { Header = original == null ? "资料类型与关联论文" : "关联论文",
                Content = classification, Foreground = WorkspaceTheme.Brush("EmberSupport"), Margin = new Thickness(0,11,0,0) });
        var error = new TextBlock { Foreground = WorkspaceTheme.Brush("EmberDanger"), Margin = new Thickness(0,7,0,0), TextWrapping = TextWrapping.Wrap };
        stack.Children.Add(error);
        save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(title.Text)) { error.Text = "请填写标题。"; title.Focus(); return; }
            if (!DateTime.TryParseExact(time.Text.Trim(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date))
            { error.Text = "时间格式为 yyyy-MM-dd HH:mm。"; time.Focus(); return; }
            var link = url.Text.Trim();
            if (link.Length > 0 && !IsWebUrl(link)) { error.Text = "请输入 http 或 https 网页地址。"; url.Focus(); return; }
            record.Title = title.Text.Trim(); record.Summary = summary.Text.Trim(); record.Url = link;
            record.Tags = tags.Text.Split(new[]{',','，','、',';','；','\n'}, StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (time.Text.Trim() != stamp) record.Created = new DateTimeOffset(date);
            if (original == null)
            {
                record.Kind = kindPicker.SelectedIndex switch { 1 => "paper", 2 => "web", 3 => "ai", 4 => "note", _ => link.Length > 0 ? "web" : "note" };
                record.Source = link.Length > 0 ? new Uri(link).Host : record.Kind switch { "ai" => "AI 对话", "paper" => "论文", "web" => "网页", _ => "个人笔记" };
            }
            foreach (var option in paperOptions)
            {
                var paperId = (string)option.Tag;
                if (option.IsChecked == true && !record.PaperIds.Contains(paperId)) record.PaperIds.Add(paperId);
                if (option.IsChecked != true) record.PaperIds.Remove(paperId);
            }
            if (!Save(record)) return;
            editor.DialogResult = true;
        };
        editor.Content = layout;
        editor.Loaded += (_, _) => title.Focus();
        var accepted = editor.ShowDialog() == true;
        if (deleted) reader?.Close();
        if (!accepted) return;
        if (original == null) RevealRecord(record); else Refresh(record.Id);
    }
}
