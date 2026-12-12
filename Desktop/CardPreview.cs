using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;

namespace TranSnowEmber;

// A separate, non-activating visual can follow the pointer past the scrolling pane.
// Snapshot before moving the row: virtualization may recycle the source container.
internal sealed class CardPreview : IDisposable
{
    private const int Padding = 18;
    private readonly Popup popup;
    private readonly Vector grab;
    private readonly nint hwnd;

    public CardPreview(ListBox list, ListBoxItem card, Point anchor)
    {
        var dpi = VisualTreeHelper.GetDpi(card);
        var image = new RenderTargetBitmap((int)Math.Ceiling(card.ActualWidth * dpi.DpiScaleX),
            (int)Math.Ceiling(card.ActualHeight * dpi.DpiScaleY), dpi.PixelsPerInchX, dpi.PixelsPerInchY, PixelFormats.Pbgra32);
        // Rendering a container directly includes its panel offset, which would
        // crop cards in the second column or below the first row.
        var frame = (Visual)card.Template.FindName("TileFrame", card);
        image.Render(frame);
        image.Freeze();
        grab = new Vector((anchor.X + Padding) * dpi.DpiScaleX, (anchor.Y + Padding) * dpi.DpiScaleY);
        var visual = new Image
        {
            Source = image, Width = card.ActualWidth, Height = card.ActualHeight,
            Margin = new Thickness(Padding), Opacity = .97,
            Effect = new DropShadowEffect { BlurRadius = 19, ShadowDepth = 5, Direction = 270, Opacity = .24 }
        };
        var start = card.TranslatePoint(new Point(), list);
        popup = new Popup
        {
            Child = visual, AllowsTransparency = true, IsHitTestVisible = false, StaysOpen = true,
            PlacementTarget = list, Placement = PlacementMode.Relative, HorizontalOffset = start.X - Padding,
            VerticalOffset = start.Y - Padding, IsOpen = true
        };
        hwnd = ((HwndSource)PresentationSource.FromVisual(visual)).Handle;
    }

    public void Follow(Point screen)
    {
        var position = screen - grab;
        // No activation, resizing or z-order changes while moving the popup.
        SetWindowPos(hwnd, 0, (int)Math.Round(position.X), (int)Math.Round(position.Y), 0, 0, 0x0015);
    }

    public void Dispose()
    {
        popup.IsOpen = false;
        popup.Child = null;
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(nint window, nint after, int x, int y, int width, int height, uint flags);
}
