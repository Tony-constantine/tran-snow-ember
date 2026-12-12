using System.Windows;
using System.Windows.Controls;

namespace TranSnowEmber;

internal sealed class CaptureTargetWindow : WorkspaceWindow
{
    private ForegroundTarget? selected;

    public CaptureTargetWindow(Window library, IReadOnlyList<ForegroundTarget> candidates)
        : base(candidates.Count>0 && candidates.All(t=>t.Application=="Zotero") ? "选择 Zotero 论文" : "选择收录来源")
    {
        ShowInTaskbar = false;
        Topmost = true;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;
        if (library.IsVisible && library.WindowState != WindowState.Minimized) Owner = library;

        var search = new TextBox { Margin = new Thickness(0,4,0,10), ToolTip="按标题筛选" };
        if (candidates.Count>5)
        {
            search.SetResourceReference(StyleProperty,"CompactField");
            Body.Children.Add(new TextBlock { Text="筛选来源" });
            Body.Children.Add(search);
        }
        if (candidates.Any(t=>t.RequiresConfirmation))
            Body.Children.Add(new TextBlock { Text=candidates.Any(t=>t.Application=="YiYang") ? "YiYang 仅提供最近文件，请核对文件名和路径后选择。也可直接指定其他文件。" : candidates.Any(t=>t.Application=="Zotero") ? "会话候选来自 Zotero 上次保存的标签，请核对后选择。" : "部分窗口未显示完整路径，选择后请指定对应文件。",
                TextWrapping=TextWrapping.Wrap, Margin=new Thickness(0,0,0,8) });
        foreach (var target in candidates)
        {
            var label = $"{target.Application}  ·  {target.Title}";
            if (target.FilePath is { } path) label += "\n"+System.IO.Path.GetDirectoryName(path);
            else if (target.RequiresConfirmation) label += target.Application=="Zotero" ? "（会话候选）" : "（选择文件）";
            var button = new Button
            {
                Content = new TextBlock { Text = label, TextWrapping=TextWrapping.Wrap, LineHeight=19, MaxHeight=57, TextTrimming = TextTrimming.CharacterEllipsis },
                ToolTip = target.FilePath ?? target.Url ?? (label + " " + target.DocumentIdentity), HorizontalContentAlignment = HorizontalAlignment.Left,
                Margin = new Thickness(0, 3, 0, 3)
            };
            button.SetResourceReference(StyleProperty, "CompactButton");
            search.TextChanged += (_,_)=>button.Visibility=label.Contains(search.Text.Trim(),StringComparison.OrdinalIgnoreCase)
                ? Visibility.Visible : Visibility.Collapsed;
            button.Click += (_, _) => { selected = target; DialogResult = true; };
            Body.Children.Add(button);
        }
        var cancel = new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 8, 0, 0) };
        cancel.SetResourceReference(StyleProperty, "CompactButton");
        Body.Children.Add(cancel);
    }

    public ForegroundTarget? Choose() => ShowDialog() == true ? selected : null;
}
