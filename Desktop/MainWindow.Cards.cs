using System.Collections.ObjectModel;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace TranSnowEmber;

public partial class MainWindow
{
    private const string CardOrderSetting = "record_card_order";

    private enum RecordOrder { Custom, Newest, Oldest, Title }

    private sealed record CardPress(RecordRow Row, Point Origin);

    private sealed class CardDrag(ObservableCollection<RecordRow> rows, RecordRow row, Point initialPosition)
    {
        public ObservableCollection<RecordRow> Rows { get; } = rows;
        public RecordRow Row { get; } = row;
        public int OriginalIndex { get; } = rows.IndexOf(row);
        public Point Position { get; set; } = initialPosition;
        public RecordRow? Target { get; set; }
        public bool InsertAfter { get; set; }
        public CardPreview? Preview { get; set; }
        public RecordCardPanel? Panel { get; set; }
    }

    private Dictionary<string, int> customCardRanks = new(StringComparer.Ordinal);
    private CardPress? cardPress;
    private CardDrag? cardDrag;
    private readonly DispatcherTimer scrollTimer = new(DispatcherPriority.Input) { Interval = TimeSpan.FromMilliseconds(20) };

    private RecordOrder SelectedRecordOrder => (RecordOrder)RecordSort.SelectedIndex;

    private void ConfigureCardOrdering()
    {
        try
        {
            if (store.GetSetting(CardOrderSetting) is { } saved)
                SetCardRanks(JsonSerializer.Deserialize<string[]>(saved) ?? []);
        }
        catch (JsonException)
        {
            // An invalid preference falls back to the workspace's date order.
        }

        RecordsList.AddHandler(PreviewMouseLeftButtonDownEvent, new MouseButtonEventHandler(RecordDragPressed), true);
        RecordsList.AddHandler(Mouse.PreviewMouseMoveEvent, new MouseEventHandler(RecordDragMoved), true);
        PreviewMouseMove += (_, e) =>
        {
            if (cardDrag is not { } drag) return;
            MoveCardDrag(drag, e.GetPosition(RecordsList));
            e.Handled = true;
        };
        PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (cardDrag is not { } drag) return;
            e.Handled = true;
            FinishCardDrag(MoveCardDrag(drag, e.GetPosition(RecordsList)));
        };
        LostMouseCapture += (_, _) =>
        {
            if (cardDrag != null && Mouse.Captured != this) CancelCardDrag();
        };
        Deactivated += (_, _) => CancelCardDrag();
        Closed += (_, _) => CancelCardDrag();
        RecordsList.SizeChanged += (_, _) => CancelCardDrag();
        scrollTimer.Tick += (_, _) =>
        {
            if (cardDrag is { } drag) AutoScrollCards(drag, drag.Panel?.ScrollOwner);
        };
    }

    private void SetCardRanks(IEnumerable<string> ids) => customCardRanks = ids
        .Where(id => !string.IsNullOrWhiteSpace(id)).Distinct(StringComparer.Ordinal)
        .Select((id, index) => (id, index)).ToDictionary(item => item.id, item => item.index, StringComparer.Ordinal);

    private IEnumerable<StudyRecord> SortRecords(IEnumerable<StudyRecord> records)
    {
        var prioritized = records.OrderByDescending(record => record.ReviewFirst);
        var ordered = SelectedRecordOrder switch
        {
            RecordOrder.Newest => prioritized.ThenByDescending(record => record.Created),
            RecordOrder.Oldest => prioritized.ThenBy(record => record.Created),
            RecordOrder.Title => prioritized.ThenBy(record => record.Title, StringComparer.CurrentCultureIgnoreCase),
            _ => prioritized.ThenBy(record => customCardRanks.GetValueOrDefault(record.Id, int.MaxValue))
                .ThenByDescending(record => record.Created)
        };
        return ordered.ThenBy(record => record.Id, StringComparer.Ordinal);
    }

    private ObservableCollection<RecordRow> CreateMoveableRows(IReadOnlyList<StudyRecord> records)
    {
        var rows = new ObservableCollection<RecordRow>();
        var controls = SelectedRecordOrder == RecordOrder.Custom ? Visibility.Visible : Visibility.Collapsed;
        for (var index = 0; index < records.Count; index++)
        {
            var row = NewRow(records[index]);
            row.ShowReorderControls = controls;
            row.CanMoveEarlier = index > 0 && records[index - 1].ReviewFirst == row.Record.ReviewFirst;
            row.CanMoveLater = index + 1 < records.Count && records[index + 1].ReviewFirst == row.Record.ReviewFirst;
            rows.Add(row);
        }
        return rows;
    }

    private void MoveRecordEarlier_Click(object sender, RoutedEventArgs e) => MoveRecordOnePlace(sender, -1);

    private void MoveRecordLater_Click(object sender, RoutedEventArgs e) => MoveRecordOnePlace(sender, 1);

    private void MoveRecordOnePlace(object sender, int direction)
    {
        if (sender is not FrameworkElement { DataContext: RecordRow row } || SelectedRecordOrder != RecordOrder.Custom)
            return;
        var position = RecordsList.Items.IndexOf(row);
        var targetPosition = position + direction;
        if (position < 0 || targetPosition < 0 || targetPosition >= RecordsList.Items.Count ||
            RecordsList.Items[targetPosition] is not RecordRow target || !SaveCardMove(row, target, direction > 0))
            return;
        Refresh(row.Record.Id);
        RecordsList.ScrollIntoView(RecordsList.SelectedItem);
        RecordsList.UpdateLayout();
        (RecordsList.ItemContainerGenerator.ContainerFromItem(RecordsList.SelectedItem) as UIElement)?.Focus();
    }

    private bool SaveCardMove(RecordRow row, RecordRow target, bool insertAfter)
    {
        var sourceId = row.Record.Id;
        var targetId = target.Record.Id;
        var all = SortRecords(store.Records).ToList();
        var sourceIndex = all.FindIndex(record => record.Id == sourceId);
        var targetIndex = all.FindIndex(record => record.Id == targetId);
        if (sourceIndex < 0 || targetIndex < 0 || sourceIndex == targetIndex ||
            all[sourceIndex].ReviewFirst != all[targetIndex].ReviewFirst)
            return false;
        var source = all[sourceIndex];
        all.RemoveAt(sourceIndex);
        if (sourceIndex < targetIndex) targetIndex--;
        all.Insert(targetIndex + (insertAfter ? 1 : 0), source);

        var ids = all.Select(record => record.Id).ToArray();
        if (!SaveSetting(CardOrderSetting, JsonSerializer.Serialize(ids))) return false;
        SetCardRanks(ids);
        var wasUpdating = updating;
        updating = true;
        RecordSort.SelectedIndex = (int)RecordOrder.Custom;
        updating = wasUpdating;
        return true;
    }

    private void RecordDragPressed(object sender, MouseButtonEventArgs e)
    {
        cardPress = null;
        if (!cards || cardDrag != null || e.Handled || e.OriginalSource is not DependencyObject element ||
            ItemsControl.ContainerFromElement(RecordsList, element) is not ListBoxItem { DataContext: RecordRow { DragEnabled: true } row } item)
            return;

        for (DependencyObject? hit = element; hit != null && hit != item; hit = ParentOfCardPart(hit))
            if (hit is ButtonBase) return;

        cardPress = new(row, e.GetPosition(RecordsList));
        // Defer ListBoxItem selection until release. A drag keeps the current detail open.
        e.Handled = true;
    }

    private static DependencyObject? ParentOfCardPart(DependencyObject node) => node switch
    {
        Visual => VisualTreeHelper.GetParent(node),
        FrameworkContentElement text => text.Parent,
        _ => null
    };

    private void RecordDragMoved(object sender, MouseEventArgs e)
    {
        if (cardPress is not { } press) return;
        if (e.LeftButton != MouseButtonState.Pressed)
        {
            cardPress = null;
            return;
        }

        var position = e.GetPosition(RecordsList);
        if (Math.Abs(position.X - press.Origin.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(position.Y - press.Origin.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        cardPress = null;
        if (!cards || RecordsList.ItemsSource is not ObservableCollection<RecordRow> rows || !rows.Contains(press.Row)) return;

        BeginCardDrag(press.Row, rows, press.Origin, position);
        e.Handled = true;
    }

    private void BeginCardDrag(RecordRow row, ObservableCollection<RecordRow> rows, Point origin, Point position)
    {
        if (RecordsList.ItemContainerGenerator.ContainerFromItem(row) is not ListBoxItem item ||
            VisualTreeHelper.GetParent(item) is not RecordCardPanel panel || !CaptureMouse()) return;

        var drag = new CardDrag(rows, row, position) { Panel = panel };
        cardDrag = drag;
        try
        {
            if (!IsKeyboardFocusWithin) Focus();
            drag.Preview = new CardPreview(RecordsList, item, RecordsList.TranslatePoint(origin, item));
            row.IsLifted = true;
            Cursor = Cursors.SizeAll;
            MoveCardDrag(drag, position);
            scrollTimer.Start();
        }
        catch
        {
            CancelCardDrag();
            throw;
        }
    }

    private bool MoveCardDrag(CardDrag drag, Point position)
    {
        drag.Position = position;
        drag.Preview?.Follow(RecordsList.PointToScreen(position));
        return PreviewCardDrop(drag);
    }

    private void CancelCardDrag()
    {
        cardPress = null;
        FinishCardDrag(false);
    }

    private void FinishCardDrag(bool accept)
    {
        if (cardDrag is not { } drag) return;
        cardDrag = null;
        scrollTimer.Stop();
        drag.Preview?.Dispose();
        drag.Row.IsLifted = false;
        ClearValue(CursorProperty);
        if (IsMouseCaptured) ReleaseMouseCapture();
        if (RecordsList.ItemsSource != drag.Rows) return;
        int currentIndex = drag.Rows.IndexOf(drag.Row);
        if (currentIndex < 0 || currentIndex == drag.OriginalIndex) return;
        var scroll = drag.Panel?.ScrollOwner;
        if (accept && drag.Target is { } target && SaveCardMove(drag.Row, target, drag.InsertAfter))
        {
            var offset = scroll?.VerticalOffset ?? 0;
            Refresh();
            RecordsList.UpdateLayout();
            scroll?.ScrollToVerticalOffset(offset);
        }
        else drag.Rows.Move(currentIndex, drag.OriginalIndex);
    }

    private bool PreviewCardDrop(CardDrag drag)
    {
        if (!cards || RecordsList.ItemsSource != drag.Rows ||
            !new Rect(RecordsList.RenderSize).Contains(drag.Position)) return false;
        var panel = drag.Panel;
        if (panel == null && RecordsList.ItemContainerGenerator.ContainerFromItem(drag.Row) is ListBoxItem item)
            panel = VisualTreeHelper.GetParent(item) as RecordCardPanel;
        if (panel == null) return false;
        int index = panel.DropIndex(RecordsList.TranslatePoint(drag.Position, panel), drag.Rows.Count);
        if (index < 0) return false;
        var target = drag.Rows[index];
        if (target.Record.ReviewFirst != drag.Row.Record.ReviewFirst) return false;
        if (target == drag.Row) return drag.Target != null;

        var from = drag.Rows.IndexOf(drag.Row);
        var to = drag.Rows.IndexOf(target);
        if (to < 0 || from < 0) return false;
        drag.Target = target;
        drag.InsertAfter = to > from;
        panel.PrepareReflow(drag.Row);
        drag.Rows.Move(from, to);
        return true;
    }

    private void AutoScrollCards(CardDrag drag, ScrollViewer? scroll)
    {
        if (scroll is null || RecordsList.ItemsSource != drag.Rows ||
            !new Rect(RecordsList.RenderSize).Contains(drag.Position))
            return;
        var offset = scroll.VerticalOffset;
        const double edge = 34;
        var speed = drag.Position.Y < edge ? -7 : drag.Position.Y > RecordsList.ActualHeight - edge ? 7 : 0;
        if (speed == 0 || speed < 0 && offset <= 0 || speed > 0 && offset >= scroll.ScrollableHeight) return;
        scroll.ScrollToVerticalOffset(offset + speed);
        RecordsList.UpdateLayout();
        PreviewCardDrop(drag);
    }
}
