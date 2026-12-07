using System;
using System.Collections.Specialized;
using System.Linq;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace TranSnowEmber;

public partial class CaptureCardWindow : Window
{
    private readonly LibraryStore store;
    private PageContext page;
    private StudyRecord? storedRecord;

    public event Action? LibraryRequested;
    public event Action? OrbRequested;
    public event Action<StudyRecord>? RecordRequested;
    public event Action<StudyRecord>? RecordSaved;

    public CaptureCardWindow(LibraryStore store, PageContext page)
    {
        this.store = store;
        this.page = page;
        InitializeComponent();
        store.Records.CollectionChanged += RecordsChanged;
        Closed += (_, _) => store.Records.CollectionChanged -= RecordsChanged;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) Dispatcher.BeginInvoke(new Action(() => CompactDock.Place(this)), DispatcherPriority.Loaded);
        };
        SizeChanged += (_, _) => { if (IsVisible && IsLoaded) CompactDock.Place(this); };
        Refresh();
    }

    public void UpdatePage(PageContext next)
    {
        bool samePreview = page.Title == next.Title && page.Summary == next.Summary && page.Url == next.Url
            && page.Source == next.Source && page.IsExample == next.IsExample && page.Tags.SequenceEqual(next.Tags);
        page = next;
        if (!samePreview) Refresh();
    }

    private void RecordsChanged(object? sender, NotifyCollectionChangedEventArgs e) => Refresh();

    private void Refresh()
    {
        bool linked = Uri.TryCreate(page.Url, UriKind.Absolute, out var url) && (url.Scheme == "http" || url.Scheme == "https");
        bool available = linked || (page.IsExample && !string.IsNullOrWhiteSpace(page.Title));
        storedRecord = available ? store.FindPage(page) : null;

        Origin.Text = available
            ? string.Join(" · ", new[] { page.IsExample ? "示例网页" : "当前网页", string.IsNullOrWhiteSpace(page.Source) ? url?.Host : page.Source }.Where(s => !string.IsNullOrWhiteSpace(s)))
            : "当前网页";
        Origin.ToolTip = linked ? page.Url : null;
        PageTitle.Text = available ? storedRecord?.Title ?? page.Title : "等待网页";
        if (available && string.IsNullOrWhiteSpace(PageTitle.Text)) PageTitle.Text = url!.Host;
        PageTitle.ToolTip = available ? PageTitle.Text : null;
        Brief.Text = available ? storedRecord?.Summary ?? page.Summary : "收到当前网页后，可在这里一键保存学习足迹。";
        Brief.Visibility = string.IsNullOrWhiteSpace(Brief.Text) ? Visibility.Collapsed : Visibility.Visible;
        var tags = (storedRecord?.Tags ?? page.Tags).Where(t => !string.IsNullOrWhiteSpace(t)).Distinct().ToList();
        TagList.ItemsSource = tags.Take(4).Select(t => "# " + t).Concat(tags.Count > 4 ? new[] { "+" + (tags.Count - 4) } : Array.Empty<string>()).ToArray();
        TagList.Visibility = available && tags.Count != 0 ? Visibility.Visible : Visibility.Collapsed;
        SaveMessage.Visibility = Visibility.Collapsed;
        SaveButton.IsEnabled = available && storedRecord == null;
        SaveButton.Content = storedRecord == null ? "保存学习足迹" : "✓  已保存";
        EditButton.Visibility = storedRecord == null ? Visibility.Collapsed : Visibility.Visible;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!SaveButton.IsEnabled) return;
        try
        {
            var record = store.Capture(page);
            Refresh();
            storedRecord = record;
            SaveButton.IsEnabled = false;
            SaveButton.Content = "✓  已保存";
            EditButton.Visibility = Visibility.Visible;
            RecordSaved?.Invoke(record);
        }
        catch (Exception error) when (error is System.IO.IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            SaveMessage.Text = "保存失败，可重试。" + error.Message;
            SaveMessage.Visibility = Visibility.Visible;
        }
    }

    private void Library_Click(object sender, RoutedEventArgs e) => LibraryRequested?.Invoke();
    private void Fold_Click(object sender, RoutedEventArgs e) => OrbRequested?.Invoke();
    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (storedRecord != null) RecordRequested?.Invoke(storedRecord);
    }
    private void HandleKeys(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape) { e.Handled = true; OrbRequested?.Invoke(); }
    }
    private void MoveCard(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.LeftButton != MouseButtonState.Pressed) return;
        DragMove();
        CompactDock.Place(this, afterDrag: true);
    }
    public void SetShortcutAvailable(bool available) =>
        SaveButton.ToolTip = available ? "Ctrl+Alt+J 可打开收录小卡" : "全局快捷键当前不可用";
}

public partial class OrbWindow : Window
{
    private PageContext page;
    private Point dragStart;
    private bool pressed;
    private bool dragged;
    private string? notice;
    private readonly DispatcherTimer noticeTimer = new() { Interval = TimeSpan.FromSeconds(2) };
    public event Action? CardRequested;

    public OrbWindow(PageContext page)
    {
        this.page = page;
        InitializeComponent();
        noticeTimer.Tick += (_, _) => { noticeTimer.Stop(); notice = null; Refresh(); };
        Closed += (_, _) => noticeTimer.Stop();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) Dispatcher.BeginInvoke(new Action(() => CompactDock.Place(this)), DispatcherPriority.Loaded);
        };
        Refresh();
    }

    public void UpdatePage(PageContext next)
    {
        if (page.Url != next.Url || page.Title != next.Title) { noticeTimer.Stop(); notice = null; }
        page = next;
        Refresh();
    }

    public void ShowStatus(string message)
    {
        noticeTimer.Stop();
        notice = message;
        Refresh();
        noticeTimer.Start();
    }

    public void SetShortcutAvailable(bool available)
    {
        Shortcut.Text = available ? "Ctrl+Alt+J" : "打开小卡";
        Refresh();
    }

    private void Refresh()
    {
        int? percent = page.Progress.HasValue ? Math.Clamp(page.Progress.Value, 0, 100) : null;
        Status.Text = notice ?? (percent.HasValue ? (page.IsExample ? "示例 " : "阅读 ") + percent + "%" :
            string.IsNullOrEmpty(page.Title) && string.IsNullOrEmpty(page.Url) ? "等待网页" : page.IsExample ? "示例网页" : "当前网页");
        AutomationProperties.SetName(OpenCard, "打开收录小卡，" + Shortcut.Text + "，" + Status.Text);
        if (percent is null or 0) { Arc.Data = null; return; }
        if (percent == 100) { Arc.Data = new EllipseGeometry(new Point(15,15),13,13); return; }
        double angle = Math.PI * percent.Value / 50;
        Point end = new(15 + 13 * Math.Sin(angle), 15 - 13 * Math.Cos(angle));
        var shape = new StreamGeometry();
        using (var ctx = shape.Open())
        {
            ctx.BeginFigure(new Point(15,2), false, false);
            ctx.ArcTo(end, new Size(13,13), 0, percent > 50, SweepDirection.Clockwise, true, false);
        }
        shape.Freeze();
        Arc.Data = shape;
    }

    private void Card_Click(object sender, RoutedEventArgs e)
    {
        if (dragged && Mouse.PrimaryDevice.LeftButton == MouseButtonState.Pressed) return;
        CardRequested?.Invoke();
    }
    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        dragStart = e.GetPosition(this);
        pressed = true;
        dragged = false;
    }
    private void TrackDrag(object sender, MouseEventArgs e)
    {
        if (!pressed || e.LeftButton != MouseButtonState.Pressed) return;
        var delta = e.GetPosition(this) - dragStart;
        if (Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance) return;
        pressed = false;
        dragged = true;
        Mouse.Capture(null);
        DragMove();
        CompactDock.Place(this, afterDrag: true);
        dragged = false;
        e.Handled = true;
    }
    private void EndDrag(object sender, MouseButtonEventArgs e)
    {
        pressed = false;
        if (dragged) e.Handled = true;
    }
}

// Keep the card and orb together when changing forms. Work in physical monitor coordinates
// to avoid jumping to the primary screen on desktops with different display scaling.
internal static class CompactDock
{
    [StructLayout(LayoutKind.Sequential)] private struct PixelPoint { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct Rect { public int Left, Top, Right, Bottom; }
    [StructLayout(LayoutKind.Sequential)] private struct MonitorInfo { public int Size; public Rect Monitor, Work; public uint Flags; }
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint flags);
    [DllImport("user32.dll")] private static extern IntPtr MonitorFromPoint(PixelPoint point, uint flags);
    [DllImport("user32.dll")] private static extern bool GetMonitorInfoW(IntPtr monitor, ref MonitorInfo info);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(IntPtr hwnd, out Rect rect);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out PixelPoint point);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);

    private static PixelPoint? monitorPoint;
    private static bool right = true;
    private static double centerY = .64;

    public static void Place(Window window, bool afterDrag = false)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero || !GetWindowRect(hwnd, out var bounds)) return;
        GetCursorPos(out var cursor);
        IntPtr monitor = afterDrag ? MonitorFromWindow(hwnd, 2) : MonitorFromPoint(monitorPoint ?? cursor, 2);
        var info = new MonitorInfo { Size = Marshal.SizeOf<MonitorInfo>() };
        if (!GetMonitorInfoW(monitor, ref info)) return;
        Rect area = info.Work;
        int width = bounds.Right - bounds.Left, height = bounds.Bottom - bounds.Top;
        int areaHeight = Math.Max(1, area.Bottom - area.Top);
        int inset = (int)Math.Ceiling(9 * VisualTreeHelper.GetDpi(window).DpiScaleX);
        if (afterDrag)
        {
            right = bounds.Left + width / 2 >= area.Left + (area.Right - area.Left) / 2;
            centerY = Math.Clamp((bounds.Top + height * .5 - area.Top) / areaHeight, 0, 1);
        }
        monitorPoint = new PixelPoint { X = (area.Left + area.Right) / 2, Y = (area.Top + area.Bottom) / 2 };
        int x = right ? Math.Max(area.Left, area.Right - width - inset) : area.Left + inset;
        int y = Math.Clamp((int)(area.Top + areaHeight * centerY - height * .5), area.Top + inset, Math.Max(area.Top + inset, area.Bottom - height - inset));
        SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, 0x15); // No resize, focus change, or z-order change.
    }
}
