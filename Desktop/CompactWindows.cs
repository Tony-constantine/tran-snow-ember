using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;

namespace TranSnowEmber;

public partial class CaptureCardWindow : Window
{
    private StudyRecord? storedRecord;
    private bool manualPending;
    private string? captureTopic;

    public event Action? LibraryRequested;
    public event Action? OrbRequested;
    public event Action<StudyRecord>? RecordRequested;
    public event Action<string, string?, string?>? ManualCaptureRequested;
    public event Action<StudyRecord>? RetrySummaryRequested;
    public event Action<StudyRecord>? AssignTopicRequested;

    public CaptureCardWindow()
    {
        InitializeComponent();
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) Dispatcher.BeginInvoke(new Action(() =>
            {
                CompactDock.Place(this);
                if (IsVisible && Content is FrameworkElement panel) QuietMotion.Enter(panel);
            }), DispatcherPriority.Loaded);
        };
        SizeChanged += (_, _) => { if (IsVisible && IsLoaded && !movingCard) CompactDock.Place(this); };
    }

    public void ShowSavedRecord(StudyRecord record)
    {
        if (manualPending)
        {
            ManualLink.Clear();
            ManualTitle.Clear();
            ManualText.Clear();
        }
        storedRecord = record;
        RenderTopic();
        ManualPanel.Visibility = Visibility.Collapsed;
        SavedPanel.Visibility = Visibility.Visible;
        SaveButton.Visibility = Visibility.Collapsed;
        EditButton.Visibility = Visibility.Visible;
        SetManualCapturePending(false);
        SetMessage(null);
        RenderSavedRecord(record);
    }

    public void ShowManualCapture(string? url = null, string? title = null, string? message = null)
    {
        storedRecord = null;
        RenderTopic();
        SavedPanel.Visibility = Visibility.Collapsed;
        ManualPanel.Visibility = Visibility.Visible;
        SaveButton.Visibility = Visibility.Visible;
        EditButton.Visibility = Visibility.Collapsed;
        if (url != null && !string.Equals(ManualLink.Text, url, StringComparison.Ordinal))
        {
            ManualLink.Text = url;
            ManualText.Clear();
            ManualTitle.Text = title ?? "";
        }
        else if (title != null) ManualTitle.Text = title;
        SetManualCapturePending(false);
        SetMessage(message, isError: false);
        Dispatcher.InvokeAsync(() =>
        {
            if (IsVisible && ManualPanel.IsVisible)
                (string.IsNullOrWhiteSpace(ManualLink.Text) ? ManualText : ManualTitle).Focus();
        }, DispatcherPriority.Input);
    }

    public void SetManualCapturePending(bool pending)
    {
        manualPending = pending;
        ManualPanel.IsEnabled = !pending;
        SaveButton.IsEnabled = !pending;
        SaveButton.Content = pending ? "正在收录…" : "收录";
        if (pending) SetMessage(null);
    }

    public void ShowManualCaptureError(string message)
    {
        SetManualCapturePending(false);
        SetMessage(message);
    }

    private void RenderSavedRecord(StudyRecord record)
    {
        PageTitle.Text = record.Title;
        PageTitle.ToolTip = record.Title;
        var validLink = TryLink(record.Url, out var uri);
        var source = string.IsNullOrWhiteSpace(record.Source) ? uri?.Host : record.Source;
        var scope = record.Capture?.Scope switch
        {
            CaptureScope.Selection => "选段",
            CaptureScope.AccessibleText => "可读文本",
            CaptureScope.LinkOnly => "仅链接",
            _ => null
        };
        Origin.Text = string.Join(" · ", new[] { source, scope }.Where(part => !string.IsNullOrWhiteSpace(part)));
        Origin.Visibility = Origin.Text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        Origin.ToolTip = validLink ? record.Url : null;
        CopyUrlButton.Visibility = validLink ? Visibility.Visible : Visibility.Collapsed;
        var summary = record.ContentSummary;
        Brief.Text = string.IsNullOrWhiteSpace(summary) && !record.SummaryCleared
            ? record.Capture?.OriginalText ?? "" : summary;
        Brief.Visibility = string.IsNullOrWhiteSpace(Brief.Text) ? Visibility.Collapsed : Visibility.Visible;
        TagList.ItemsSource = record.Tags.Take(4).Select(tag => "# " + tag)
            .Concat(record.Tags.Count > 4 ? ["+" + (record.Tags.Count - 4)] : Array.Empty<string>()).ToArray();
        TagList.Visibility = record.Tags.Count == 0 ? Visibility.Collapsed : Visibility.Visible;

        var hasOriginalText = !string.IsNullOrWhiteSpace(record.Capture?.OriginalText);
        SummaryStatus.Text = !string.IsNullOrWhiteSpace(summary) || record.SummaryCleared ? "" : record.SummaryState switch
        {
            CaptureSummaryState.Pending => "AI 总结待生成",
            CaptureSummaryState.Running => "正在生成 AI 总结…",
            CaptureSummaryState.Failed => "AI 总结生成失败",
            _ => hasOriginalText ? "尚未生成 AI 总结" : ""
        };
        SummaryStatus.SetResourceReference(TextBlock.ForegroundProperty,
            record.SummaryState == CaptureSummaryState.Failed ? "EmberDanger" : "EmberMuted");
        SummaryStatus.Visibility = SummaryStatus.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
        RetrySummaryButton.Content = record.SummaryState == CaptureSummaryState.Failed ? "重试" : "生成总结";
        RetrySummaryButton.Visibility = hasOriginalText && !record.SummaryCleared && string.IsNullOrWhiteSpace(summary) &&
            record.SummaryState is CaptureSummaryState.None or CaptureSummaryState.Failed
            ? Visibility.Visible : Visibility.Collapsed;
        SummaryRow.Visibility = SummaryStatus.Visibility == Visibility.Visible || RetrySummaryButton.Visibility == Visibility.Visible
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        if (!ManualPanel.IsVisible || !SaveButton.IsEnabled) return;
        var url = ManualLink.Text.Trim();
        var title = ManualTitle.Text.Trim();
        var text = ManualText.Text;
        if (url.Length == 0 && string.IsNullOrWhiteSpace(text))
        {
            SetMessage("填写链接或粘贴原文后即可收录。");
            ManualLink.Focus();
            return;
        }
        if (url.Length > 0 && !TryLink(url, out _))
        {
            SetMessage("请输入完整的 HTTP 或 HTTPS 链接。");
            ManualLink.Focus();
            return;
        }
        ManualCaptureRequested?.Invoke(url, title.Length == 0 ? null : title, string.IsNullOrWhiteSpace(text) ? null : text);
    }

    private void Paste_Click(object sender, RoutedEventArgs e)
    {
        try
        {
            var text = Clipboard.GetText();
            if (string.IsNullOrWhiteSpace(text))
            {
                SetMessage("剪贴板里没有可粘贴的文字。");
                return;
            }
            var trimmed = text.Trim();
            if (!trimmed.Any(char.IsWhiteSpace) && TryLink(trimmed, out _))
            {
                ManualLink.Text = trimmed;
                ManualLink.Focus();
            }
            else
            {
                ManualText.Focus();
                var caret = ManualText.SelectionStart;
                ManualText.SelectedText = text;
                ManualText.CaretIndex = caret + text.Length;
            }
            SetMessage(null);
        }
        catch (ExternalException)
        {
            SetMessage("暂时无法读取剪贴板，请稍后再试。");
        }
    }

    private void Copy_Click(object sender, RoutedEventArgs e)
    {
        if (storedRecord is null || !TryLink(storedRecord.Url, out _)) return;
        try
        {
            Clipboard.SetText(storedRecord.Url);
            SetMessage("已复制链接。", isError: false);
        }
        catch (ExternalException) { SetMessage("暂时无法复制链接，请稍后再试。"); }
    }

    private void RetrySummary_Click(object sender, RoutedEventArgs e)
    {
        if (storedRecord is not null) RetrySummaryRequested?.Invoke(storedRecord);
    }

    public void SetCaptureTopic(string? topic)
    {
        captureTopic = topic;
        RenderTopic();
    }

    private void RenderTopic()
    {
        var mode = storedRecord is null ? "收录小卡" : "收录详情";
        ModeTitle.Text = captureTopic is null ? mode : $"{mode} · {captureTopic}";
        ModeTitle.ToolTip = ModeTitle.Text;
        AssignTopicButton.Visibility = storedRecord is not null &&
            (captureTopic is null || !storedRecord.Tags.Contains(captureTopic, StringComparer.OrdinalIgnoreCase))
            ? Visibility.Visible : Visibility.Collapsed;
    }

    private void AssignTopic_Click(object sender, RoutedEventArgs e)
    {
        if (storedRecord is not null) AssignTopicRequested?.Invoke(storedRecord);
    }

    private void SetMessage(string? message, bool isError = true)
    {
        SaveMessage.Text = message ?? "";
        SaveMessage.Visibility = string.IsNullOrWhiteSpace(message) ? Visibility.Collapsed : Visibility.Visible;
        SaveMessage.SetResourceReference(TextBlock.ForegroundProperty, isError ? "EmberDanger" : "EmberMuted");
        if (SaveMessage.Visibility == Visibility.Visible)
            UIElementAutomationPeer.CreatePeerForElement(SaveMessage)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }

    private static bool TryLink(string url, out Uri? parsed)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out parsed) && parsed.Scheme is ("http" or "https") && parsed.Host.Length > 0) return true;
        parsed = null;
        return false;
    }

    private void Library_Click(object sender, RoutedEventArgs e) => LibraryRequested?.Invoke();
    private void Fold_Click(object sender, RoutedEventArgs e) => OrbRequested?.Invoke();
    private void Edit_Click(object sender, RoutedEventArgs e)
    {
        if (storedRecord is not null) RecordRequested?.Invoke(storedRecord);
    }
    private void HandleKeys(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        if (movingCard) FinishMove(false);
        else OrbRequested?.Invoke();
    }

    private bool movingCard;
    private Point cardStart;
    private Point pointerStart;

    private void MoveCard(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || !CompactDock.TryGetPosition(this, out cardStart) ||
            !CompactDock.TryGetPointer(out pointerStart) || !CardGrip.CaptureMouse()) return;
        movingCard = true;
        e.Handled = true;
    }

    private void FollowPointer(object sender, MouseEventArgs e)
    {
        if (!movingCard) return;
        if (CompactDock.TryGetPointer(out var pointer)) CompactDock.Move(this, cardStart + (pointer - pointerStart));
        if (e.LeftButton == MouseButtonState.Released) FinishMove(true);
        e.Handled = true;
    }

    private void MoveEnded(object sender, MouseButtonEventArgs e) => FollowPointer(sender, e);
    private void MoveInterrupted(object sender, MouseEventArgs e) => FinishMove(false);

    private void FinishMove(bool commit)
    {
        if (!movingCard) return;
        movingCard = false;
        if (CardGrip.IsMouseCaptured) CardGrip.ReleaseMouseCapture();
        if (commit) CompactDock.Place(this, afterDrag: true);
        else CompactDock.Move(this, cardStart);
    }
}

public enum CaptureOrbState { Ready, Unidentified, Unsaved, Saving, Saved, Ambiguous, Error }

public partial class OrbWindow : Window
{
    private const int WindowExtendedStyle = -20;
    private const int NoActivateStyle = 0x08000000;
    private const int MouseActivateMessage = 0x21;
    private const int DoNotActivate = 3;

    private CaptureOrbState state;
    private string? stateMessage;
    private string? notice;
    private bool shortcutAvailable = true;
    private string? captureTopic;
    private bool oneShotTopic;
    private bool pressed;
    private bool dragged;
    private Point pressPointer;
    private Point pressPosition;
    private readonly DispatcherTimer pointerTimer = new() { Interval = TimeSpan.FromMilliseconds(16) };
    private readonly DispatcherTimer noticeTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    public event Action? CaptureRequested;
    public event Action? ZoteroRequested;
    public event Action? ManualCaptureRequested;
    public event Action? LibraryRequested;
    public event Action? TopicRequested;
    public event Action? AutomaticTopicRequested;

    public OrbWindow()
    {
        InitializeComponent();
        pointerTimer.Tick += (_, _) =>
        {
            if (CompactDock.IsLeftButtonDown) MoveWhilePressed();
            else FinishPress();
        };
        noticeTimer.Tick += (_, _) => { noticeTimer.Stop(); notice = null; Render(); };
        Closed += (_, _) => { CancelPress(); noticeTimer.Stop(); };
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible) Dispatcher.BeginInvoke(new Action(() =>
            {
                CompactDock.Place(this);
                if (IsVisible && Content is FrameworkElement panel) QuietMotion.Enter(panel);
            }), DispatcherPriority.Loaded);
            else CancelPress();
        };
        Render();
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var handle = new WindowInteropHelper(this).Handle;
        var style = GetWindowLongW(handle, WindowExtendedStyle);
        SetWindowLongW(handle, WindowExtendedStyle, style | NoActivateStyle);
        HwndSource.FromHwnd(handle)?.AddHook(PreventMouseActivation);
    }

    private static IntPtr PreventMouseActivation(IntPtr hwnd, int message, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (message != MouseActivateMessage) return IntPtr.Zero;
        handled = true;
        return (IntPtr)DoNotActivate;
    }

    public void SetState(CaptureOrbState next, string? message = null)
    {
        if (state == next && stateMessage == message) return;
        state = next;
        stateMessage = message;
        noticeTimer.Stop();
        notice = null;
        Render();
    }

    public void ShowStatus(string message)
    {
        noticeTimer.Stop();
        notice = message;
        Render();
        noticeTimer.Start();
    }

    public void SetShortcutAvailable(bool available)
    {
        shortcutAvailable = available;
        Render();
    }

    public void SetCaptureTopic(string? topic, bool oneShot = false)
    {
        if (captureTopic == topic && oneShotTopic == oneShot) return;
        captureTopic = topic;
        oneShotTopic = oneShot;
        Render();
    }

    private void Render()
    {
        TopicLabel.Text = captureTopic ?? "待匹配知识点";
        Status.Text = state switch
        {
            CaptureOrbState.Unsaved => "可收录",
            CaptureOrbState.Saving => "正在收录",
            CaptureOrbState.Saved => "已收录",
            CaptureOrbState.Ambiguous => "未确认来源",
            CaptureOrbState.Unidentified => "未识别来源",
            CaptureOrbState.Error => "收录失败",
            _ => "点击收录"
        };
        if (!string.IsNullOrWhiteSpace(notice)) Status.Text = notice;
        Status.SetResourceReference(TextBlock.ForegroundProperty, state switch
        {
            CaptureOrbState.Saved => "EmberSuccess",
            CaptureOrbState.Ambiguous => "EmberWarning",
            CaptureOrbState.Error => "EmberDanger",
            _ => "EmberMuted"
        });
        var action = state == CaptureOrbState.Saved ? "查看已收录网页" : "收录当前内容";
        var shortcuts = shortcutAvailable ? "（Ctrl+Alt+J）" : "";
        var details = stateMessage ?? Status.Text;
        var contextLabel = captureTopic is null ? "根据当前资料匹配知识点" :
            oneShotTopic ? $"下次收录 · {captureTopic}" : $"自动匹配 · {captureTopic}";
        OpenCard.ToolTip = $"{contextLabel}\n{details}\n{action}{shortcuts} · 右键指定知识点或手动粘贴";
        AutomationProperties.SetName(OpenCard, $"{action}，{details}");
        if (state == CaptureOrbState.Saving)
        {
            var shape = new StreamGeometry();
            using (var context = shape.Open())
            {
                context.BeginFigure(new Point(15, 2), false, false);
                context.ArcTo(new Point(28, 15), new Size(13, 13), 0, false, SweepDirection.Clockwise, true, false);
            }
            shape.Freeze();
            Arc.Data = shape;
        }
        else Arc.Data = state == CaptureOrbState.Saved ? new EllipseGeometry(new Point(15, 15), 13, 13) : null;
    }

    private void RequestCapture()
    {
        if (state != CaptureOrbState.Saving) CaptureRequested?.Invoke();
    }
    private void Card_Click(object sender, RoutedEventArgs e) => RequestCapture();
    private void Zotero_Click(object sender, RoutedEventArgs e) => ZoteroRequested?.Invoke();
    private void Manual_Click(object sender, RoutedEventArgs e) => ManualCaptureRequested?.Invoke();
    private void Topic_Click(object sender, RoutedEventArgs e) => TopicRequested?.Invoke();
    private void AutomaticTopic_Click(object sender, RoutedEventArgs e) => AutomaticTopicRequested?.Invoke();
    private void Library_Click(object sender, RoutedEventArgs e) => LibraryRequested?.Invoke();

    private void StartDrag(object sender, MouseButtonEventArgs e)
    {
        if (!CompactDock.TryGetPosition(this, out pressPosition) || !CompactDock.TryGetPointer(out pressPointer)) return;
        pressed = true;
        dragged = false;
        OpenCard.CaptureMouse();
        pointerTimer.Start();
        e.Handled = true;
    }

    private void MoveWhilePressed()
    {
        if (!pressed || !CompactDock.TryGetPointer(out var pointer)) return;
        var delta = pointer - pressPointer;
        var dpi = VisualTreeHelper.GetDpi(this);
        if (!dragged && Math.Abs(delta.X) < SystemParameters.MinimumHorizontalDragDistance * dpi.DpiScaleX &&
            Math.Abs(delta.Y) < SystemParameters.MinimumVerticalDragDistance * dpi.DpiScaleY) return;
        dragged = true;
        CompactDock.Move(this, pressPosition + delta);
    }

    private void EndDrag(object sender, MouseButtonEventArgs e)
    {
        if (!pressed) return;
        e.Handled = true;
        FinishPress();
    }

    private void FinishPress()
    {
        if (!pressed) return;
        MoveWhilePressed();
        var didDrag = dragged;
        CancelPress();
        if (didDrag) CompactDock.Place(this, afterDrag: true);
        else if (CompactDock.ContainsPointer(this)) RequestCapture();
    }

    private void CancelPress()
    {
        pressed = false;
        dragged = false;
        pointerTimer.Stop();
        if (OpenCard.IsMouseCaptured) OpenCard.ReleaseMouseCapture();
    }

    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr hwnd, int index);
    [DllImport("user32.dll")] private static extern int SetWindowLongW(IntPtr hwnd, int index, int value);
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
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int w, int h, uint flags);

    private static PixelPoint? monitorPoint;
    private static bool right = true;
    private static double centerY = .64;
    private static PixelPoint? freeCard;

    internal static bool IsLeftButtonDown => (GetAsyncKeyState(1) & 0x8000) != 0;

    internal static bool TryGetPointer(out Point point)
    {
        var found = GetCursorPos(out var cursor);
        point = new Point(cursor.X, cursor.Y);
        return found;
    }

    internal static bool TryGetPosition(Window window, out Point point)
    {
        var found = GetWindowRect(new WindowInteropHelper(window).Handle, out var rect);
        point = new Point(rect.Left, rect.Top);
        return found;
    }

    internal static void Move(Window window, Point position) =>
        SetWindowPos(new WindowInteropHelper(window).Handle, IntPtr.Zero, (int)position.X, (int)position.Y, 0, 0, 0x15);

    internal static bool ContainsPointer(Window window) =>
        GetWindowRect(new WindowInteropHelper(window).Handle, out var rect) && GetCursorPos(out var point) &&
        point.X >= rect.Left && point.X < rect.Right && point.Y >= rect.Top && point.Y < rect.Bottom;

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
            // Keep a free-standing card where it was released until the orb is moved.
            freeCard = window is CaptureCardWindow ? new PixelPoint { X = bounds.Left, Y = bounds.Top } : null;
            right = bounds.Left + width / 2 >= area.Left + (area.Right - area.Left) / 2;
            centerY = Math.Clamp((bounds.Top + height * .5 - area.Top) / areaHeight, 0, 1);
        }
        monitorPoint = new PixelPoint { X = (area.Left + area.Right) / 2, Y = (area.Top + area.Bottom) / 2 };
        int x = right ? Math.Max(area.Left, area.Right - width - inset) : area.Left + inset;
        int y = Math.Clamp((int)(area.Top + areaHeight * centerY - height * .5), area.Top + inset, Math.Max(area.Top + inset, area.Bottom - height - inset));
        if (window is CaptureCardWindow && freeCard is { } saved)
        {
            x = Math.Clamp(saved.X, area.Left + inset, Math.Max(area.Left + inset, area.Right - width - inset));
            y = Math.Clamp(saved.Y, area.Top + inset, Math.Max(area.Top + inset, area.Bottom - height - inset));
        }
        SetWindowPos(hwnd, IntPtr.Zero, x, y, 0, 0, 0x15); // No resize, focus change, or z-order change.
    }
}
