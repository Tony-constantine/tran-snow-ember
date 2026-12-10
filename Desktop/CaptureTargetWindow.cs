using System.Windows;
using System.Windows.Controls;

namespace TranSnowEmber;

internal sealed class CaptureTargetWindow : WorkspaceWindow
{
    private ForegroundTarget? selected;

    public CaptureTargetWindow(Window library, IReadOnlyList<ForegroundTarget> candidates)
        : base("选择收录来源")
    {
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (library.IsVisible && library.WindowState != WindowState.Minimized) Owner = library;

        foreach (var target in candidates)
        {
            var label = $"{target.Application}  ·  {target.Title}";
            var button = new Button
            {
                Content = new TextBlock { Text = label, TextTrimming = TextTrimming.CharacterEllipsis },
                ToolTip = target.Url ?? label, HorizontalContentAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 3, 0, 3)
            };
            button.SetResourceReference(StyleProperty, "CompactButton");
            button.Click += (_, _) => { selected = target; DialogResult = true; };
            Body.Children.Add(button);
        }
        var cancel = new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 8, 0, 0) };
        cancel.SetResourceReference(StyleProperty, "CompactButton");
        Body.Children.Add(cancel);
    }

    public ForegroundTarget? Choose() => ShowDialog() == true ? selected : null;
}
