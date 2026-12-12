using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace TranSnowEmber;

public partial class MainWindow : Window
{
    private static readonly Geometry MoonIcon = Geometry.Parse("M13.5,9.8 A5.8,5.8 0 0 1 6.2,2.5 A5.8,5.8 0 1 0 13.5,9.8 Z");
    private static readonly Geometry SunIcon = Geometry.Parse("M11.2,8 A3.2,3.2 0 1 1 4.8,8 A3.2,3.2 0 1 1 11.2,8 M8,1.2v1.6 M8,13.2v1.6 M1.2,8h1.6 M13.2,8h1.6 M3.2,3.2l1.1,1.1 M11.7,11.7l1.1,1.1 M12.8,3.2l-1.1,1.1 M4.3,11.7l-1.1,1.1");
    private static readonly Geometry MaximizeIcon = Geometry.Parse("M2.5,2.5 H13.5 V13.5 H2.5 Z");
    private static readonly Geometry RestoreIcon = Geometry.Parse("M5.5,5.5 V2.5 H13.5 V10.5 H10.5 M2.5,5.5 H10.5 V13.5 H2.5 Z");
    public static readonly DependencyProperty NavigationRowHeightProperty = DependencyProperty.Register(
        nameof(NavigationRowHeight), typeof(double), typeof(MainWindow), new PropertyMetadata(32d));

    public double NavigationRowHeight
    {
        get => (double)GetValue(NavigationRowHeightProperty);
        private set => SetValue(NavigationRowHeightProperty, value);
    }

    private readonly LibraryStore store;
    private readonly KnowledgeGraphView graph;
    private readonly StudyRouteView studyRoute;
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
    private bool narrowReader;
    private bool NarrowReading => ActualWidth is > 0 and <= 920;
    private GridLength detailWidth = new(1, GridUnitType.Star);
    private TopicRow[] topicRows = [];
    private string? topic;
    private string? lastVisibleShortcut;
    private string? kind;
    private string? activeCaptureTopic;
    private bool pendingCaptureOverride;
    private Window? reader;
    private ContentControl? readerContent;
    private RecordRow? selected;

    public event Action? CardRequested;
    public event Action? ZoteroRequested;
    public event Action? PasteRequested;
    public event Action? OrbRequested;
    public event Action? WorkspaceSettingsRequested;
    public event Action<StudyRecord>? CaptureSummaryRequested;
    public event Action<string?>? CaptureTopicRequested;
    public event Action? TopicImportRequested;
    public event Action<StudyRecord>? FetchCapturedTextRequested;

    public string? ViewedTopic => topic;

    public void ShowKnowledgePoint(string topic) => Navigate(topic, false, false);

    public void SetActiveCaptureTopic(string? topic, bool oneShot = false)
    {
        var next = string.IsNullOrWhiteSpace(topic) ? null : topic;
        if (string.Equals(activeCaptureTopic, next, StringComparison.Ordinal) && pendingCaptureOverride == oneShot) return;
        activeCaptureTopic = next;
        pendingCaptureOverride = oneShot;
        UpdateCaptureTopicControls();
    }

    public MainWindow(LibraryStore store)
    {
        this.store = store;
        WorkspaceTheme.SetDark(store.GetSetting("theme") == "dark");
        InitializeComponent();
        RecordsList.PreviewMouseWheel += QuietMotion.Wheel;
        DetailBody.PreviewMouseWheel += QuietMotion.Wheel;
        AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler((_, e) =>
        {
            if (e.OriginalSource is Button button && button.IsVisible) QuietMotion.Press(button);
        }), true);
        ConfigureCardOrdering();
        graph = new KnowledgeGraphView();
        GraphPane.Child = graph;
        graph.RecordSelected += GraphSelected;
        studyRoute = new StudyRouteView(this, store);
        RouteHost.Content = studyRoute;
        studyRoute.MaterialSelected += RouteSelected;
        studyRoute.FocusChanged += focused =>
        {
            LibraryArea.Visibility = focused ? Visibility.Collapsed : Visibility.Visible;
            if (!focused) QuietMotion.Enter(LibraryArea);
            ApplyDetailLayout();
        };
        CollectionPane.SizeChanged += (_, _) =>
        {
            studyRoute.Fit(CollectionPane.ActualWidth, CollectionPane.ActualHeight);
            RecordsHeading.Visibility = CollectionPane.ActualHeight < 300 ? Visibility.Collapsed : Visibility.Visible;
        };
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
        store.TopicChanged += OnTopicChanged;
        WorkspaceTheme.Changed += ThemeChanged;
        SizeChanged += (_, e) =>
        {
            if (e.HeightChanged) NavigationRowHeight = e.NewSize.Height <= 620 ? 27 : 32;
            ApplyToolbarLayout();
            ApplyDetailLayout();
            if (e.HeightChanged && e.NewSize.Height < e.PreviousSize.Height) BringTopicShortcutIntoView();
        };
        StateChanged += (_, _) => UpdateResizeWindowControl();
        Closed += (_, _) =>
        {
            ready = false;
            searchTimer.Stop();
            WorkspaceTheme.Changed -= ThemeChanged;
            store.Records.CollectionChanged -= RecordsChanged;
            store.TopicChanged -= OnTopicChanged;
        };
        cards = store.GetSetting("record_layout") == "cards";
        ApplyRecordLayout();
        ready = true;
        ReadLibraryIndex();
        UpdateResizeWindowControl();
        ThemeChanged();
    }

    public sealed class RecordRow : System.ComponentModel.INotifyPropertyChanged
    {
        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
        public bool IsLifted
        {
            get;
            internal set
            {
                if (field == value) return;
                field = value;
                PropertyChanged?.Invoke(this, new(nameof(IsLifted)));
            }
        }

        public RecordRow(StudyRecord record, IReadOnlyList<StudyRecord> relatedPapers)
        {
            Record = record;
            RelatedPapers = relatedPapers;
        }

        public StudyRecord Record { get; }
        public IReadOnlyList<StudyRecord> RelatedPapers { get; }
        public bool CanMoveEarlier { get; internal set; }
        public bool CanMoveLater { get; internal set; }
        public bool DragEnabled => CanMoveEarlier || CanMoveLater;
        public Visibility ShowReorderControls { get; internal set; }
        public Visibility RelatedVisibility => RelatedPapers.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        public string Title => Record.Title;
        public override string ToString() => Title;
        public IReadOnlyList<string> Tags => Record.Tags;
        public string Summary => string.IsNullOrWhiteSpace(Record.ContentSummary) ? "尚未填写总结" : Record.ContentSummary;
        public Visibility SummaryVisibility => string.IsNullOrWhiteSpace(Record.ContentSummary) && SummaryStatus.Length != 0
            ? Visibility.Collapsed : Visibility.Visible;
        public Visibility CaptureVisibility => Record.Capture is null ? Visibility.Collapsed : Visibility.Visible;
        public Visibility CaptureTextVisibility => string.IsNullOrWhiteSpace(Record.Capture?.OriginalText) ? Visibility.Collapsed : Visibility.Visible;
        public Visibility FetchTextVisibility =>
            (Record.Capture == null || Record.Capture.Scope == CaptureScope.LinkOnly)
            && PublicArticleReader.IsEligible(Record.Capture?.Url ?? Record.Url) ? Visibility.Visible : Visibility.Collapsed;
        public Visibility AiActionVisibility => CaptureTextVisibility == Visibility.Visible &&
            !Record.SummaryCleared && string.IsNullOrWhiteSpace(Record.ContentSummary) &&
            Record.SummaryState is CaptureSummaryState.None or CaptureSummaryState.Failed
            ? Visibility.Visible : Visibility.Collapsed;
        public string AiActionLabel => Record.SummaryState == CaptureSummaryState.Failed ? "重试" : "生成总结";
        public string CaptureScopeLabel => Record.Capture?.Scope == CaptureScope.LinkOnly && Record.Url.Length == 0 ? (Record.Kind == "paper" ? "已收录论文信息" : "本地文件关联") : Record.Capture?.Scope switch
        {
            CaptureScope.Selection => "收录选段",
            CaptureScope.AccessibleText => "收录可读文本",
            _ => "仅收录链接"
        };
        public string SummaryStatus => Record.SummaryCleared || !string.IsNullOrWhiteSpace(Record.ContentSummary) ? "" : Record.SummaryState switch
        {
            CaptureSummaryState.Pending => "等待生成总结",
            CaptureSummaryState.Running => "本机模型正在生成总结…",
            CaptureSummaryState.Failed => "生成失败。" + Record.SummaryError,
            _ => ""
        };
        public Visibility SummaryStatusVisibility => SummaryStatus.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        public string SuggestedTags => "建议知识点 · " + string.Join("、", Record.SuggestedTags);
        public Visibility SuggestedTagsVisibility => Record.SuggestedTags.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        private string KindLabel => KindName(Record.Kind);
        public string Provenance => string.IsNullOrWhiteSpace(Record.Source) || Record.Source == KindLabel ? KindLabel : $"{Record.Source} · {KindLabel}";
        public string Metadata => $"{Provenance}   {Record.Created.ToLocalTime():yyyy 年 M 月 d 日 HH:mm}";
        public string ShortDate => Record.Created.ToLocalTime().ToString("yyyy-MM-dd");
        public string Subtitle => $"{Provenance}  ·  {ShortDate}";
        public string RowContext => string.Join(" · ", Record.Tags.Take(2));
        public string CardContext => Record.Tags.Count > 0 ? RowContext :
            string.IsNullOrWhiteSpace(Record.ContentSummary) ? Record.Capture?.OriginalText ?? "" : Record.ContentSummary;
        public Visibility ContextVisibility => Record.Tags.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        public Visibility CardContextVisibility => string.IsNullOrWhiteSpace(CardContext) ? Visibility.Collapsed : Visibility.Visible;
        public string Mark => Record.Kind switch
        {
            "paper" => "论", "ai" => "AI", "note" => "记",
            _ when Record.Source.Contains("知乎") || Record.Url.Contains("zhihu.com", StringComparison.OrdinalIgnoreCase) => "知",
            _ when Record.Url.Contains("mp.weixin.qq.com", StringComparison.OrdinalIgnoreCase) => "微",
            _ when Record.Url.Contains("github.com", StringComparison.OrdinalIgnoreCase) => "GH",
            _ when Record.Url.Contains("juejin.cn", StringComparison.OrdinalIgnoreCase) => "掘",
            _ when Record.Source.Contains("CSDN", StringComparison.OrdinalIgnoreCase) => "C",
            _ => "↗"
        };
        public Brush Tile => WorkspaceTheme.Brush(Record.Kind switch
        {
            "paper" => "EmberPaperTint", "ai" => "EmberSuccessTint", _ when Mark == "微" => "EmberSuccessTint", _ => "EmberSupportTint"
        });
        public Brush Ink => WorkspaceTheme.Brush(Record.Kind switch
        {
            "paper" => "EmberPaper", "ai" => "EmberSuccess", _ when Mark == "微" => "EmberSuccess", _ => "EmberSupport"
        });
        public string Star => Record.ReviewFirst ? "★" : "☆";
        public Brush StarInk => WorkspaceTheme.Brush(Record.ReviewFirst ? "EmberWarning" : "EmberMuted");
        public string StarLabel => Record.ReviewFirst ? "取消复习优先" : "设为复习优先";
        public string OriginalLabel => LocalDocuments.Supported(OriginalAddress) ? "打开文件 ↗" : "打开原文 ↗";
        public string? OriginalAddress => IsWebUrl(Record.Url) ? Record.Url : ZoteroReader.OpenLink(Record.Capture?.DocumentIdentity) ?? Record.LocalFiles.FirstOrDefault(LocalDocuments.Supported);
        public Visibility OriginalVisibility => OriginalAddress != null ? Visibility.Visible : Visibility.Collapsed;
    }

    public sealed record TopicRow(string Name, int Count, int SourceCount)
    {
        public string Caption => $"{Count} 条记录 · {SourceCount} 个来源";
    }

    private static string KindName(string kind) => kind switch { "paper" => "论文", "ai" => "AI 对话", "note" => "笔记", _ => "网页" };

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

        LibraryCount.Text = store.Records.Count.ToString(CultureInfo.CurrentCulture);
        PriorityCount.Text = store.Records.Count(record => record.ReviewFirst).ToString(CultureInfo.CurrentCulture);
        ReadTopicIndex();
        studyRoute.UpdateLibrary(store.Records);
    }

    private void ReadTopicIndex()
    {
        var entries = store.Records.SelectMany(record => record.Tags.Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(tag => (Tag: tag, Source: string.IsNullOrWhiteSpace(record.Source) ? KindName(record.Kind) : record.Source)))
            .ToLookup(entry => entry.Tag, StringComparer.OrdinalIgnoreCase);
        topicRows = store.ReadTopicNames()
            .Select(name => new TopicRow(name, entries[name].Count(), entries[name]
                .Select(entry => entry.Source).Distinct(StringComparer.OrdinalIgnoreCase).Count()))
            .OrderByDescending(entry => entry.Count)
            .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToArray();
        TopicCount.Text = topicRows.Length.ToString(CultureInfo.CurrentCulture);
        AllTopicCount.Text = TopicCount.Text;
        AutomationProperties.SetName(AllTopics, $"查看全部 {topicRows.Length} 个知识点");
    }

    private void ApplyToolbarLayout()
    {
        var windowWidth = ActualWidth > 0 ? ActualWidth : Width;
        var railWidth = windowWidth <= 1100 ? 196 : 220;
        var inset = windowWidth <= 1100 ? 18 : 24;
        var narrow = windowWidth <= 1020 && !topicIndex;
        CollectionPane.Margin = new Thickness(inset, ActualHeight < 650 ? 6 : 16, inset, 8);
        RailColumn.Width = new GridLength(railWidth);
        SectionTitleColumn.Width = new GridLength(Math.Clamp((windowWidth - railWidth - inset * 2) * .2, 146, 216));
        PageToolbar.Padding = new Thickness(inset, 0, inset, 0);
        PageToolbarRow.Height = new GridLength(narrow ? 88 : 58);
        Grid.SetColumnSpan(SectionTitleSlot, narrow ? 3 : 1);
        Grid.SetColumn(ReadingTabs, narrow ? 3 : 1);
        ReadingTabs.HorizontalAlignment = narrow ? HorizontalAlignment.Right : HorizontalAlignment.Left;
        Grid.SetRow(PopupMode, narrow ? 1 : 0);
        Grid.SetColumn(PopupMode, narrow ? 0 : 2);
        PopupMode.HorizontalAlignment = narrow ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
        PopupMode.Margin = narrow ? new Thickness(0, 4, 0, 0) : new Thickness(7, 0, 0, 0);
        Grid.SetRow(LibraryActions, narrow ? 1 : 0);
        LibraryActions.Margin = new Thickness(7, narrow ? 4 : 0, 0, 0);
    }

    private void Refresh(string? desiredId = null)
    {
        if (!ready || updating) return;
        CancelCardDrag();
        updating = true;
        try
        {
            searchTimer.Stop();
            var preserve = desiredId ?? selected?.Record.Id;
            var words = Normalize(Search.Text).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            var filtered = words.Length > 0 || kind != null;
            studyRoute.ShowInScope(!topicIndex && !priorityOnly && !graphVisible && words.Length == 0, topic);
            RouteHost.Visibility = studyRoute.Visibility;
            CollectionPane.Visibility = !topicIndex && !graphVisible ? Visibility.Visible : Visibility.Collapsed;
            GraphPane.Visibility = !topicIndex && graphVisible ? Visibility.Visible : Visibility.Collapsed;
            TopicIndex.Visibility = topicIndex ? Visibility.Visible : Visibility.Collapsed;
            ((FrameworkElement)ViewTabs.Parent).Visibility = topicIndex ? Visibility.Collapsed : Visibility.Visible;
            PopupMode.Visibility = topicIndex ? Visibility.Collapsed : Visibility.Visible;
            TopicImportButton.Visibility = topicIndex ? Visibility.Visible : Visibility.Collapsed;
            ApplyToolbarLayout();
            DeleteTopicButton.Visibility = RenameTopicButton.Visibility = topic is null ? Visibility.Collapsed : Visibility.Visible;
            UpdateCaptureTopicControls();
            SectionTitle.Text = topic ?? (topicIndex ? "知识点索引" : priorityOnly ? "复习优先" : "学习记录库");
            SectionTitle.ToolTip = SectionTitle.Text;
            SearchHint.Text = topicIndex ? "搜索知识点" : topic != null ? "搜索相关资料" : "搜索学习记录";
            AutomationProperties.SetName(Search, SearchHint.Text);
            UpdateSearchControls();
            Highlight(LibraryNav, !topicIndex && !priorityOnly && topic == null);
            Highlight(TopicNav, topicIndex);
            Highlight(PriorityNav, priorityOnly);
            Highlight(ListMode, !graphVisible, "EmberSurface");
            Highlight(GraphMode, graphVisible, "EmberSurface");
            Highlight(RowsMode, !cards);
            Highlight(CardsMode, cards);
            RedrawTopics();
            foreach (Button button in TopicItems.Children) Highlight(button, string.Equals((string)button.Tag, topic, StringComparison.OrdinalIgnoreCase));
            ApplyDetailLayout();

            if (topicIndex)
            {
                var matching = topicRows.Where(entry => words.All(word => Contains(entry.Name, word))).ToArray();
                TopicList.ItemsSource = matching;
                TopicResults.Text = $"搜索结果 · {matching.Length} 个知识点";
                TopicResults.Visibility = filtered ? Visibility.Visible : Visibility.Collapsed;
                EmptyTopics.Visibility = matching.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
                EmptyTopicTitle.Text = filtered ? "没有匹配的知识点" : "还没有知识点";
                EmptyTopicHint.Text = filtered ? "可以换个关键词。" : "创建一个知识点，稍后归入学习资料。";
                EmptyTopicAction.Content = filtered ? "清除搜索" : "新增知识点";
                SetDetail(null);
                return;
            }

            QuickLabel.Text = kind=="note" ? "收录文件" : "快速收录";
            System.Windows.Automation.AutomationProperties.SetName(QuickCapture,QuickLabel.Text);
            foreach (var button in KindFilter.Children.OfType<Button>()) Highlight(button, string.Equals(kind, button.Tag as string, StringComparison.Ordinal));
            var questionMatches = studyRoute.SearchQuestions(words);
            var records = store.Records.Where(record =>
                (!priorityOnly || record.ReviewFirst) &&
                (topic == null || record.Tags.Contains(topic, StringComparer.OrdinalIgnoreCase)) &&
                (kind == null || record.Kind == kind) &&
                (questionMatches.Contains(record.Id) || words.All(word => Contains(record.Title, word) || Contains(record.ContentSummary, word)
                    || Contains(record.Source, word) || Contains(record.Url, word)
                    || Contains(record.Capture?.OriginalText ?? "", word)
                    || record.LocalFiles.Any(file => Contains(file, word))
                    || record.Tags.Any(tag => Contains(tag, word)))));

            var matches = SortRecords(records).ToArray();
            var rows = CreateMoveableRows(matches);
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
            RecordsLabel.Text = priorityOnly ? "优先复习" : words.Length > 0 ? "搜索结果" : "学习资料";
            RecordsTotal.Text = $"{rows.Count} 条记录";
            QuestionResults.Visibility = questionMatches.Count>0 && matches.Any(r=>questionMatches.Contains(r.Id)) ?
                Visibility.Visible : Visibility.Collapsed;
            RecordsHeading.BorderThickness = new Thickness(0, RouteHost.Visibility == Visibility.Visible ? 1 : 0, 0, 0);
            RecordsHeading.Padding = new Thickness(0, RouteHost.Visibility == Visibility.Visible ? 9 : 0, 0, 0);
            EmptyState.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            if (rows.Count == 0) SetEmptyMessage(filtered);
            UpdateRecordPresentation();
        }
        finally
        {
            updating = false;
        }
    }

    private void RedrawTopics()
    {
        const int shortcutLimit = 6;
        AllTopics.Visibility = topicRows.Length > shortcutLimit ? Visibility.Visible : Visibility.Collapsed;
        var tags = topicRows.Take(shortcutLimit).Select(entry => entry.Name).ToArray();
        if (tags.Length == shortcutLimit && topic != null && !tags.Contains(topic, StringComparer.OrdinalIgnoreCase) &&
            topicRows.FirstOrDefault(entry => string.Equals(entry.Name, topic, StringComparison.OrdinalIgnoreCase)) is { } current)
            tags[^1] = current.Name;
        if (TopicItems.Children.OfType<Button>().Select(button => (string)button.Tag).SequenceEqual(tags))
        {
            if (lastVisibleShortcut != topic) BringTopicShortcutIntoView();
            return;
        }

        var focusedName = TopicItems.Children.OfType<Button>().FirstOrDefault(button => button.IsKeyboardFocusWithin)?.Tag as string;
        TopicItems.Children.Clear();
        foreach (var name in tags)
        {
            var label = new TextBlock { Text = name, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
            var dot = new System.Windows.Shapes.Ellipse { Width = 7, Height = 7, Margin = new Thickness(5, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            dot.SetResourceReference(System.Windows.Shapes.Shape.FillProperty, "EmberSupport");
            var labelWithDot = new DockPanel();
            labelWithDot.Children.Add(dot);
            labelWithDot.Children.Add(label);
            var button = new Button { Content = labelWithDot, Tag = name, Style = (Style)FindResource("NavigationRailButton"), ToolTip = name };
            AutomationProperties.SetName(button, name);
            button.Click += (_, _) => Navigate(name, false, false);
            TopicItems.Children.Add(button);
            if (string.Equals(name, focusedName, StringComparison.OrdinalIgnoreCase)) button.Focus();
        }
        BringTopicShortcutIntoView();
    }

    private void BringTopicShortcutIntoView()
    {
        lastVisibleShortcut = topic;
        var current = TopicItems.Children.OfType<Button>()
            .FirstOrDefault(button => string.Equals(button.Tag as string, topic, StringComparison.OrdinalIgnoreCase));
        if (current is null) return;
        Dispatcher.InvokeAsync(() =>
        {
            if (current.IsLoaded && string.Equals(current.Tag as string, topic, StringComparison.OrdinalIgnoreCase))
                current.BringIntoView();
        }, DispatcherPriority.Loaded);
    }

    private static void Highlight(Button button, bool active, string activeBackground = "EmberSelected")
    {
        if (active)
        {
            button.SetResourceReference(BackgroundProperty, activeBackground);
            button.SetResourceReference(ForegroundProperty, "EmberText");
        }
        else
        {
            button.ClearValue(BackgroundProperty);
            button.ClearValue(ForegroundProperty);
        }
        if (activeBackground == "EmberSurface")
        {
            if (active) button.SetResourceReference(BorderBrushProperty, "EmberText");
            else button.ClearValue(BorderBrushProperty);
        }
        button.FontWeight = active ? FontWeights.SemiBold : FontWeights.Normal;
    }

    private void ReaderChanged(object sender, DependencyPropertyChangedEventArgs args)
    {
        if (args.NewValue is RecordRow row && (args.OldValue as RecordRow)?.Record.Id != row.Record.Id)
            QuietMotion.Reset((ScrollViewer)sender);
    }

    private void SetDetail(RecordRow? row)
    {
        if (row != null && selected?.Record.Id != row.Record.Id)
        {
            QuietMotion.Enter(DetailBody);
            if (readerContent != null) QuietMotion.Enter(readerContent);
        }
        selected = row;
        studyRoute.MarkReading(row?.Record.Id);
        DetailBody.Content = row;
        DetailBody.Visibility = row == null ? Visibility.Collapsed : Visibility.Visible;
        EmptyDetail.Visibility = row == null ? Visibility.Visible : Visibility.Collapsed;
        if (readerContent != null) readerContent.Content = row;
        ApplyDetailLayout();
    }

    private void Navigate(string? nextTopic, bool priority, bool index)
    {
        updating = true;
        QuietMotion.Enter(index ? TopicIndex : CollectionPane);
        narrowReader = false;
        topic = nextTopic;
        priorityOnly = priority;
        topicIndex = index;
        graphVisible = false;
        detailClosed = false;
        Search.Clear();
        kind = null;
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
        else ReopenDetail();
    }

    private void RecordsChanged(object? sender, NotifyCollectionChangedEventArgs e) => QueueLibraryRefresh();

    private void QueueLibraryRefresh()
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
        narrowReader = false;
        followGraphPaper = useGraph && !graphVisible;
        QuietMotion.Enter(useGraph ? GraphPane : CollectionPane);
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

    private void QuestionResults_Click(object sender, RoutedEventArgs e)
    {
        var words = Normalize(Search.Text).Split((char[]?)null,StringSplitOptions.RemoveEmptyEntries);
        var visible = RecordsList.Items.OfType<RecordRow>().Select(row=>row.Record.Id).ToHashSet();
        studyRoute.OpenMatches(words,visible,record =>
        {
            Navigate(null,false,false);
            studyRoute.StartAt(record);
            Refresh(record.Id);
        });
    }

    private void StartRoute_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { DataContext: RecordRow row }) return;
        reader?.Close();
        Navigate(null, false, false);
        studyRoute.StartAt(row.Record);
        RouteHost.Visibility = studyRoute.Visibility;
        Refresh(row.Record.Id);
        if (RecordsList.SelectedItem != null) RecordsList.ScrollIntoView(RecordsList.SelectedItem);
    }

    private void RouteSelected(StudyRecord record)
    {
        if (NarrowReading && !PopupPreferred) studyRoute.ExitFocus();
        var row = RecordsList.Items.OfType<RecordRow>().FirstOrDefault(item => item.Record.Id == record.Id);
        RecordsList.SelectedItem = row;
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
            readerContent.PreviewMouseWheel += QuietMotion.Wheel;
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
        bool show = selected != null && !topicIndex && !PopupPreferred && !detailClosed;
        if (!NarrowReading || !show) narrowReader = false;
        bool besideList = show && !NarrowReading;
        show = besideList || narrowReader;
        ReadingColumn.MinWidth = besideList ? Math.Min(485, Math.Max(280, ActualWidth - RailColumn.Width.Value - 285)) : 280;
        DetailColumn.MinWidth = besideList ? 275 : 0;
        DetailColumn.Width = besideList ? detailWidth : new GridLength(0);
        Divider.Width = new GridLength(besideList ? 7 : 0);
        Grid.SetColumn(DetailBorder, narrowReader ? 0 : 2);
        CloseReader.Visibility = narrowReader ? Visibility.Collapsed : Visibility.Visible;
        ReaderBack.Visibility = narrowReader ? Visibility.Visible : Visibility.Collapsed;
        CollectionPane.IsEnabled = GraphPane.IsEnabled = !narrowReader;
        DetailBorder.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        DetailSplitter.Visibility = besideList ? Visibility.Visible : Visibility.Collapsed;
    }

    private void ReopenDetail()
    {
        if (NarrowReading && !PopupPreferred && selected != null)
        {
            narrowReader = true;
            QuietMotion.Enter(DetailBody);
        }
        else if (!detailClosed) return;
        detailClosed = false;
        ApplyDetailLayout();
        if (narrowReader) ReaderBack.Focus();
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
        studyRoute.RefreshColors();
        ThemeGlyph.Data = WorkspaceTheme.IsDark ? SunIcon : MoonIcon;
        ThemeToggle.ToolTip = action;
        AutomationProperties.SetName(ThemeToggle, action);
        Refresh();
    }

    private void UpdateResizeWindowControl()
    {
        bool maximized = WindowState == WindowState.Maximized;
        var action = maximized ? "还原窗口大小" : "最大化窗口";
        ResizeWindowGlyph.Data = maximized ? RestoreIcon : MaximizeIcon;
        ResizeWindowButton.ToolTip = action;
        AutomationProperties.SetName(ResizeWindowButton, action);
    }

    private void MinimizeWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.MinimizeWindow(this);
    private void ResizeWindow_Click(object sender, RoutedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) SystemCommands.RestoreWindow(this);
        else SystemCommands.MaximizeWindow(this);
    }
    private void CloseWindow_Click(object sender, RoutedEventArgs e) => SystemCommands.CloseWindow(this);

    private void Splitter_Changed(object sender, DragCompletedEventArgs e) => detailWidth = DetailColumn.Width;
    private void CloseDetail_Click(object sender, RoutedEventArgs e)
    {
        if (narrowReader)
        {
            narrowReader = false;
            ApplyDetailLayout();
            QuietMotion.Enter(graphVisible ? GraphPane : CollectionPane);
            if (graphVisible) GraphPane.Focus();
            else RecordsList.Focus();
            return;
        }
        detailClosed = true;
        ApplyDetailLayout();
    }

    private void Window_KeyDown(object sender, KeyEventArgs e)
    {
        if (cardDrag != null)
        {
            if (e.Key == Key.Escape) CancelCardDrag();
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && narrowReader)
        {
            CloseDetail_Click(this, e);
            e.Handled = true;
            return;
        }
        if (e.Key == Key.Escape && studyRoute.IsFocusedRoute)
        {
            studyRoute.ExitFocus();
            e.Handled = true;
            return;
        }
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
        if (selected != null && !NarrowReading) ReopenDetail();
    }

    private void Records_Clicked(object sender, MouseButtonEventArgs e)
    {
        var press = cardPress;
        cardPress = null;
        if (cardDrag != null || ItemsControl.ContainerFromElement(RecordsList, e.OriginalSource as DependencyObject)
            is not ListBoxItem { DataContext: RecordRow row } item) return;
        if (press != null && press.Row != row) return;
        DependencyObject? hit = e.OriginalSource as DependencyObject;
        while (hit != null && hit != item)
        {
            if (hit is ButtonBase or FrameworkElement { Name: "CardDragHandle" }) return;
            hit = ParentOfCardPart(hit);
        }
        if (press != null) item.Focus();
        RecordsList.SelectedItem = row;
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
        narrowReader = false;
        UpdateSearchControls();
        searchTimer.Stop();
        searchTimer.Start();
    }

    private void ClearSearch_Click(object sender, RoutedEventArgs e) { Search.Clear(); Search.Focus(); }
    private void Projection_Changed(object sender, SelectionChangedEventArgs e) => Refresh();

    private void Kind_Click(object sender, RoutedEventArgs e)
    {
        QuietMotion.Enter(RecordsList);
        kind = (sender as Button)?.Tag as string;
        Refresh();
    }

    private void SetEmptyMessage(bool filtered)
    {
        (EmptyList.Text, EmptyHint.Text, EmptyAction.Content) = (filtered, priorityOnly, topic != null) switch
        {
            (true, _, _) => ("没有找到匹配记录", "试试其他关键词，或清除当前筛选。", "清除筛选"),
            (_, true, _) => ("还没有优先复习的资料", "点亮资料旁的星标，复习时可以在这里找到。", "浏览全部记录"),
            (_, _, true) => ("这个知识点还没有资料", "添加记录，或为已有记录添加这个知识点。", "添加记录"),
            _ => ("暂无学习记录", "添加网页、论文或笔记，开始记录。", "添加记录")
        };
    }

    private void EmptyAction_Click(object sender, RoutedEventArgs e)
    {
        if (kind != null || !string.IsNullOrWhiteSpace(Search.Text))
        {
            kind = null;
            Search.Clear();
            Refresh();
        }
        else if (priorityOnly) Navigate(null, false, false);
        else EditRecord(null);
    }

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

    private void EmptyTopicAction_Click(object sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrWhiteSpace(Search.Text)) ClearSearch_Click(sender, e);
        else EditTopic(null);
    }

    private void TopicIndex_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && e.NewSize.Width > 0) TopicList.Tag = TileWidth(e.NewSize.Width, 302);
    }

    private void ChangeCardLayout(bool showCards)
    {
        if (cards == showCards) return;
        if (!SaveSetting("record_layout", showCards ? "cards" : "compact")) return;
        QuietMotion.Enter(RecordsList);
        cards = showCards;
        ApplyDetailLayout();
        ApplyRecordLayout();
        UpdateRecordPresentation();
    }

    private void ApplyRecordLayout()
    {
        RecordsList.ItemContainerStyle = (Style)FindResource(cards ? "RecordTileContainer" : "RecordContainer");
        RecordsList.ItemsPanel = (ItemsPanelTemplate)FindResource(cards ? "RecordCardsPanel" : "RecordRowsPanel");
        RecordsList.ItemTemplate = (DataTemplate)RecordsList.FindResource(cards ? "RecordCardsTemplate" : "RecordRowsTemplate");
        Highlight(RowsMode, !cards);
        Highlight(CardsMode, cards);
    }

    private void RecordsFrame_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (ready && e.WidthChanged) UpdateRecordPresentation();
    }

    private void UpdateRecordPresentation()
    {
        bool columns = !cards && RecordsFrame.ActualWidth > 680;
        bool hasRecords = RecordsList.HasItems;
        RecordsList.Tag = cards ? "cards" : columns ? "columns" : "rows";
        RecordHeaders.Visibility = columns && hasRecords ? Visibility.Visible : Visibility.Collapsed;
        bool separateCards = cards && hasRecords;
        RecordsFrame.BorderThickness = new Thickness(0);
        if (separateCards) RecordsFrame.Background = Brushes.Transparent;
        else RecordsFrame.SetResourceReference(Border.BackgroundProperty, "EmberSurface");
    }

    private static double TileWidth(double availableWidth, double targetWidth)
    {
        double width = Math.Max(1, availableWidth - 11);
        int columnCount = Math.Max(1, (int)(width / targetWidth));
        return Math.Floor(width / columnCount);
    }

    private void Library_Click(object sender, RoutedEventArgs e) => Navigate(null, false, false);
    private void Topics_Click(object sender, RoutedEventArgs e) => Navigate(null, false, true);
    private void CaptureTopicSetup_Click(object sender, RoutedEventArgs e) => CaptureTopicRequested?.Invoke(null);
    private void CaptureTopicViewed_Click(object sender, RoutedEventArgs e)
    {
        if (ViewedTopic is { } current) CaptureTopicRequested?.Invoke(current);
    }
    private void TopicImport_Click(object sender, RoutedEventArgs e) => TopicImportRequested?.Invoke();

    private void UpdateCaptureTopicControls()
    {
        CaptureTopicViewed.Visibility = topic != null && (!pendingCaptureOverride || !string.Equals(topic, activeCaptureTopic, StringComparison.OrdinalIgnoreCase))
            ? Visibility.Visible : Visibility.Collapsed;
        var label = activeCaptureTopic == null ? "收录知识点 · 自动匹配"
            : $"{(pendingCaptureOverride ? "下次收录" : "自动匹配")} · {activeCaptureTopic}";
        if (CaptureTopicStatus.Text == label) return;
        CaptureTopicStatus.Text = label;
        CaptureTopicStatus.ToolTip = label;
        CaptureTopicStatus.SetResourceReference(TextBlock.ForegroundProperty, activeCaptureTopic == null ? "EmberMuted" : "EmberSupport");
        UIElementAutomationPeer.FromElement(CaptureTopicStatus)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
    private void Priority_Click(object sender, RoutedEventArgs e) => Navigate(null, true, false);
    private void List_Click(object sender, RoutedEventArgs e) => SwitchView(false);
    private void Graph_Click(object sender, RoutedEventArgs e) => SwitchView(true);
    private void Rows_Click(object sender, RoutedEventArgs e) => ChangeCardLayout(false);
    private void Cards_Click(object sender, RoutedEventArgs e) => ChangeCardLayout(true);
    private void Card_Click(object sender, RoutedEventArgs e) => CardRequested?.Invoke();
    private void Zotero_Click(object sender, RoutedEventArgs e) => ZoteroRequested?.Invoke();
    private void Paste_Click(object sender, RoutedEventArgs e) => PasteRequested?.Invoke();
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
    private void CaptureSummary_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is RecordRow row) CaptureSummaryRequested?.Invoke(row.Record);
    }
    private void FetchCapturedText_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is RecordRow { FetchTextVisibility: Visibility.Visible } row)
            FetchCapturedTextRequested?.Invoke(row.Record);
    }
    private void Original_Click(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is not RecordRow { OriginalAddress: string address }) return;
        try
        {
            if (LocalDocuments.Supported(address)) LocalDocuments.Open(address);
            else Process.Start(new ProcessStartInfo(address) { UseShellExecute = true });
        }
        catch (Exception ex) { MessageBox.Show(this, ex.Message, "无法打开原文", MessageBoxButton.OK, MessageBoxImage.Warning); }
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
    internal static StudyRecord Copy(StudyRecord r) => new() { Id = r.Id, Title = r.Title, Kind = r.Kind, Source = r.Source,
        Url = r.Url, Created = r.Created, Summary = r.Summary, SummaryCleared = r.SummaryCleared,
        LocalFiles = r.LocalFiles.ToList(), Tags = r.Tags.ToList(), PaperIds = r.PaperIds.ToList(), ReviewFirst = r.ReviewFirst, Revision = r.Revision };

    private void EditRecord(StudyRecord? original) => EditWithFiles(original,null);
    private void EditWithFiles(StudyRecord? original,string[]? files)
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
        footer.Children.Add(cancel);
        footer.Children.Add(save);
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
                if (MessageBox.Show(editor, $"确定删除“{original.Title}”？\n相关路线引用会移除，以它为起点的疑问也会删除。其他资料与本地文件保留。", "删除学习记录",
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
        FileEditor(editor, stack, record, title,files);
        var tags = Field("标签（用逗号分隔）", string.Join("，", record.Tags));
        string stamp = record.Created.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
        var time = Field("收录时间", stamp);
        var summary = Field("内容总结", original?.ContentSummary ?? "", true);
        var summaryEdited = false;
        summary.TextChanged += (_, _) => summaryEdited = true;
        var url = Field("原网页链接（可选）", record.Url);
        var classification = new StackPanel { Margin = new Thickness(12,4,0,0) };
        var kindPicker = new ComboBox { ItemsSource = new[] { "自动识别", "论文", "网页", "AI 对话", "个人笔记" },
            SelectedIndex = 0, MinWidth = 115, Style = (Style)FindResource("Choice"), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0,4,0,4) };
        kindPicker.SelectedIndex = original?.Kind switch { "paper"=>1, "web"=>2, "ai"=>3, "note"=>4, _=>0 };
        classification.Children.Add(new TextBlock { Text = "资料类型" });
        classification.Children.Add(kindPicker);
        var paperOptions = new List<CheckBox>();
        foreach (var paper in store.Records.Where(r => r.Kind == "paper" && r.Id != record.Id).OrderBy(r => r.Title))
        {
            var box = new CheckBox { Content = new TextBlock { Text = paper.Title, TextWrapping = TextWrapping.Wrap },
                Tag = paper.Id, IsChecked = record.PaperIds.Contains(paper.Id), Foreground = WorkspaceTheme.Brush("EmberText"),
                Margin = new Thickness(0,4,0,2) };
            classification.Children.Add(box); paperOptions.Add(box);
        }
        if (classification.Children.Count > 0)
            stack.Children.Add(new Expander { Header = "资料类型与关联论文",
                Content = classification, Foreground = WorkspaceTheme.Brush("EmberSupport"), Margin = new Thickness(0,11,0,0) });
        var error = new TextBlock { Foreground = WorkspaceTheme.Brush("EmberDanger"), Margin = new Thickness(0,7,0,0), TextWrapping = TextWrapping.Wrap };
        stack.Children.Add(error);
        save.Click += (_, _) =>
        {
            if (string.IsNullOrWhiteSpace(title.Text)) { error.Text = "请填写标题。"; title.Focus(); return; }
            if (!DateTime.TryParseExact(time.Text.Trim(), "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.AssumeLocal, out var date))
            { error.Text = "时间格式为 yyyy-MM-dd HH:mm。"; time.Focus(); return; }
            var keepsOriginalUrl = original is not null && url.Text == original.Url;
            var link = keepsOriginalUrl ? url.Text : url.Text.Trim();
            if (link.Length > 0 && !keepsOriginalUrl && !IsWebUrl(link))
            { error.Text = "请输入 http 或 https 网页地址。"; url.Focus(); return; }
            record.Title = title.Text.Trim(); record.Url = link;
            if (summaryEdited)
            {
                record.Summary = summary.Text.Trim();
                record.SummaryCleared = record.Summary.Length == 0;
            }
            record.Tags = tags.Text.Split(new[]{',','，','、',';','；','\n'}, StringSplitOptions.TrimEntries|StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            if (time.Text.Trim() != stamp) record.Created = new DateTimeOffset(date);
            record.Kind = kindPicker.SelectedIndex switch
            {
                1 => "paper", 2 => "web", 3 => "ai", 4 => "note",
                _ => record.LocalFiles.Count == 0 && link.Length > 0 ? "web" : "note"
            };
            if (original?.Kind=="paper" && record.Kind!="paper" && store.Records.Any(r=>r.PaperIds.Contains(record.Id)))
            {
                error.Text="其他资料仍关联这篇论文。请先解除关联，再更改类型。";
                error.BringIntoView();
                return;
            }
            if (original == null || original.Capture == null &&
                (original.Kind != record.Kind || original.Url != link || (original.LocalFiles.Count==0)!=(record.LocalFiles.Count==0)))
                record.Source = record.LocalFiles.Count>0 && record.Kind=="note" ? "本地文件" :
                    IsWebUrl(link) ? new Uri(link).Host :
                    record.Kind switch { "ai" => "AI 对话", "paper" => "论文", "web" => "网页", _ => "个人笔记" };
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
        if (original == null)
        {
            var keepNotes = record.Kind=="note" && (kind=="note" || files!=null);
            RevealRecord(record);
            if (keepNotes) { kind="note"; Refresh(record.Id); }
        }
        else Refresh(record.Id);
    }
}
