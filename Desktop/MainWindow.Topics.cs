using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace TranSnowEmber;

public partial class MainWindow
{
    private void CreateTopic_Click(object sender, RoutedEventArgs e) => EditTopic(null);

    private void RenameTopic_Click(object sender, RoutedEventArgs e)
    {
        if (topic is { } current)
            EditTopic(current);
    }

    private void DeleteTopic_Click(object sender, RoutedEventArgs e)
    {
        if (topic is not { } current) return;
        int count = store.Records.Count(r => r.Tags.Contains(current, StringComparer.OrdinalIgnoreCase));
        if (MessageBox.Show(this, $"删除知识点“{current}”？\n将解除与 {count} 条资料的关联，资料和学习路线都会保留。",
            "删除知识点", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try
        {
            store.DeleteTopic(current);
            Navigate(null, false, true);
        }
        catch (Exception error) { MessageBox.Show(this, error.Message, "未能删除知识点"); }
    }

    private void EditTopic(string? current)
    {
        var editor = new TopicEditorWindow(this, current,
            name => current is null ? store.CreateTopic(name) : store.RenameTopic(current, name));
        if (editor.ShowDialog() == true && current is null)
            ShowKnowledgePoint(editor.SavedName);
    }

    private void OnTopicChanged(string? previous, string? name)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.InvokeAsync(() => OnTopicChanged(previous, name));
            return;
        }

        if (previous is not null && topic == previous)
            topic = name;
        QueueLibraryRefresh();
    }
}

internal sealed class TopicEditorWindow : WorkspaceWindow
{
    public TopicEditorWindow(Window owner, string? currentName, Func<string, string> save)
        : base(currentName is null ? "新增知识点" : "重命名知识点", owner)
    {
        Width = 385;
        var name = new TextBox
        {
            Text = currentName ?? "", MaxLength = 100, MinHeight = 34, Margin = new Thickness(0, 4, 0, 12)
        };
        name.SetResourceReference(StyleProperty, "CompactField");
        AutomationProperties.SetName(name, "知识点名称");
        Body.Children.Add(new TextBlock { Text = "知识点名称" });
        Body.Children.Add(name);
        CaptureTopicWindow.AddConfirmation(this, Body, currentName is null ? "创建" : "保存", () =>
        {
            try
            {
                SavedName = save(name.Text);
                return true;
            }
            catch (Exception error) when (WorkspaceStartup.IsDataError(error))
            {
                Report(error.Message, true);
                name.Focus();
                return false;
            }
        });
        Loaded += (_, _) =>
        {
            name.Focus();
            name.SelectAll();
        };
    }

    public string SavedName { get; private set; } = "";
}
