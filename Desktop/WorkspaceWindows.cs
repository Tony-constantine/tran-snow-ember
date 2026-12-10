using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Text.Json;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;

namespace TranSnowEmber;

internal abstract class WorkspaceWindow : Window
{
    protected readonly StackPanel Body = new();
    private readonly TextBlock status = new() { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 8, 0, 0) };

    protected WorkspaceWindow(string title, Window? owner = null)
    {
        Title = title;
        Width = 525;
        MaxHeight = 650;
        SizeToContent = SizeToContent.Height;
        ResizeMode = ResizeMode.NoResize;
        ShowInTaskbar = owner is null;
        Owner = owner;
        WindowStartupLocation = owner is null ? WindowStartupLocation.CenterScreen : WindowStartupLocation.CenterOwner;
        FontFamily = new System.Windows.Media.FontFamily("Segoe UI, Microsoft YaHei UI");
        FontSize = 13;
        UseLayoutRounding = true;
        SetResourceReference(BackgroundProperty, "EmberSurface");
        SetResourceReference(ForegroundProperty, "EmberText");
        var layout = new DockPanel { Margin = new Thickness(20, 14, 20, 16) };
        var heading = new TextBlock { Text = title, FontWeight = FontWeights.SemiBold, FontSize = 19,
            Margin = new Thickness(0, 0, 0, 11) };
        DockPanel.SetDock(heading, Dock.Top);
        layout.Children.Add(heading);
        AutomationProperties.SetLiveSetting(status, AutomationLiveSetting.Polite);
        DockPanel.SetDock(status, Dock.Bottom);
        layout.Children.Add(status);
        layout.Children.Add(new ScrollViewer { Content = Body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        Content = layout;
    }

    protected void Report(string text, bool error = false)
    {
        status.Text = text;
        status.Visibility = text.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        status.SetResourceReference(TextBlock.ForegroundProperty, error ? "EmberDanger" : "EmberMuted");
    }

    protected void ActionRow(string label, Func<Task> run, bool primary = false)
    {
        var button = new Button
        {
            Content = label, Height = 34, Margin = new Thickness(0, 3, 0, 3),
            HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 3, 10, 3),
            HorizontalAlignment = HorizontalAlignment.Stretch, Cursor = System.Windows.Input.Cursors.Hand
        };
        button.SetResourceReference(StyleProperty, primary ? "CompactPrimaryButton" : "CompactButton");
        button.Click += async (_, _) =>
        {
            Body.IsEnabled = false;
            Report("");
            try { await run(); }
            catch (Exception error) when (WorkspaceStartup.IsDataError(error))
            {
                Report(error.Message, error: true);
            }
            finally { Body.IsEnabled = true; }
        };
        Body.Children.Add(button);
    }

    protected void AddPath(TextBlock block)
    {
        block.TextWrapping = TextWrapping.Wrap;
        block.SetResourceReference(TextBlock.ForegroundProperty, "EmberMuted");
        block.Margin = new Thickness(0, 0, 0, 10);
        Body.Children.Add(block);
    }

    protected void WaitUntilDone(System.ComponentModel.CancelEventArgs e) => e.Cancel = !Body.IsEnabled;
}

internal sealed class WorkspaceSetupWindow : WorkspaceWindow
{
    private readonly bool remember;
    private readonly TextBlock location = new();
    private string root;
    private LibraryStore? opened;

    internal WorkspaceSetupWindow(string root, bool remember) : base("打开雪烬工作区")
    {
        this.root = root;
        this.remember = remember;
        AddPath(location);
        Refresh();
        ActionRow("选择工作区目录…", SelectRoot);
        ActionRow("打开已有资料库", () => Finish(requireExisting: true));
        ActionRow("创建空库", () => Finish(), primary: true);
        ActionRow("导入桌面原型记录…", async () =>
        {
            var path = WorkspaceStartup.ChooseLegacy(this);
            if (path is null) return;
            Report("正在读取旧版记录…");
            var preview = await Task.Run(() => LibraryStore.PreviewInitialLegacy(path));
            Report("");
            if (WorkspaceStartup.ConfirmImport(this, preview)) await Finish(import: preview);
        });
        ActionRow("从备份恢复…", async () =>
        {
            var archive = WorkspaceDataWindow.ChooseBackup(this);
            if (archive is null) return;
            var target = WorkspaceDataWindow.ChooseRecoveryFolder(this);
            if (target is null) return;
            Report("正在校验备份…");
            await Task.Run(() => WorkspaceBackup.Restore(archive, target));
            root = target;
            Refresh();
            await Finish(requireExisting: true);
        });
        ActionRow("载入演示记录", () => Finish(samples: true));
        Closing += (_, e) => { if (opened is null) WaitUntilDone(e); };
    }

    internal LibraryStore? Open() { ShowDialog(); return opened; }

    private void Refresh() => location.Text = WorkspaceStartup.DatabasePath(root);

    private Task SelectRoot()
    {
        var picker = new OpenFolderDialog { Title = "选择本机工作区目录", InitialDirectory = root };
        if (picker.ShowDialog(this) == true) { root = picker.FolderName; Refresh(); }
        return Task.CompletedTask;
    }

    private Task Finish(LegacyImportPreview? import = null, bool samples = false, bool requireExisting = false)
    {
        if (!requireExisting && File.Exists(WorkspaceStartup.DatabasePath(root)))
            throw new InvalidOperationException("这个工作区已包含资料库。请打开已有资料库或选择其他目录。");
        var store = new LibraryStore(root, import, samples, import?.ErrorCount > 0, requireExisting);
        try
        {
            if (remember && !string.Equals(Path.TrimEndingDirectorySeparator(store.WorkspaceRoot),
                Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory), StringComparison.OrdinalIgnoreCase))
                WorkspaceStartup.SaveSelection(store.WorkspaceRoot);
            opened = store;
            Close();
        }
        catch
        {
            store.Dispose();
            throw;
        }
        return Task.CompletedTask;
    }
}

internal sealed class WorkspaceDataWindow : WorkspaceWindow
{
    internal string? RequestedRoot { get; private set; }

    internal WorkspaceDataWindow(Window owner, LibraryStore store) : base("数据与工作区", owner)
    {
        AddPath(new TextBlock { Text = store.DatabasePath });
        ActionRow("本机 Ollama 模型…", async () =>
        {
            Report("正在检测本机 Ollama…");
            var storedModel = store.GetSetting(OllamaSummaryClient.ModelSetting) ?? "";
            string[] models;
            string connection;
            try
            {
                models = await new OllamaSummaryClient().ListModels();
                connection = models.Length == 0 ? "已连接，尚未安装模型。" : $"已连接，检测到 {models.Length} 个本机模型。";
            }
            catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
            {
                models = [];
                connection = "当前无法连接本机 Ollama，仍可停用自动摘要或保留原设置。";
            }
            var picker = new OllamaModelWindow(this, models, storedModel, connection);
            if (picker.ShowDialog() == true)
            {
                store.SetSetting(OllamaSummaryClient.ModelSetting, picker.Selection);
                Report(picker.Selection.Length == 0 ? "自动摘要已停用。" : "已选择 " + picker.Selection);
            }
            else Report("");
        });
        ActionRow("打开数据目录", () =>
        {
            Process.Start(new ProcessStartInfo(Path.GetDirectoryName(store.DatabasePath)!) { UseShellExecute = true });
            return Task.CompletedTask;
        });
        ActionRow("导入桌面原型记录…", async () =>
        {
            var path = WorkspaceStartup.ChooseLegacy(this);
            if (path is null) return;
            Report("正在读取旧版记录…");
            var preview = await Task.Run(() => store.PreviewLegacyImport(path));
            Report("");
            if (!WorkspaceStartup.ConfirmImport(this, preview)) return;
            Report("正在导入…");
            var result = await Task.Run(() => store.CommitLegacyImport(preview, validRowsOnly: preview.ErrorCount > 0));
            Report($"新增 {result.Added} 条，已导入 {result.Existing} 条，冲突 {result.Conflicts} 条，问题 {result.Issues.Count} 项。");
        });
        ActionRow("导出备份…", async () =>
        {
            var save = new SaveFileDialog
            {
                Title = "导出雪烬备份", Filter = "雪烬 ZIP 备份 (*.zip)|*.zip",
                InitialDirectory = store.WorkspaceRoot,
                FileName = $"TranSnowEmber-Backup-{DateTime.UtcNow:yyyyMMdd-HHmmss}Z.zip",
                OverwritePrompt = false
            };
            if (save.ShowDialog(this) != true) return;
            Report("正在生成备份…");
            await Task.Run(() => WorkspaceBackup.Export(store, save.FileName));
            Report("已导出 " + save.FileName);
        }, primary: true);
        ActionRow("恢复到新工作区…", async () =>
        {
            var archive = ChooseBackup(this);
            if (archive is null) return;
            var target = ChooseRecoveryFolder(this);
            if (target is null) return;
            Report("正在校验备份…");
            await Task.Run(() => WorkspaceBackup.Restore(archive, target));
            if (MessageBox.Show(this, $"备份已恢复到\n{target}\n\n现在切换到这个工作区？",
                "恢复完成", MessageBoxButton.YesNo, MessageBoxImage.Information) == MessageBoxResult.Yes)
                SwitchTo(target);
            else Report("已恢复到 " + target);
        });
        ActionRow("切换已有工作区…", () =>
        {
            var picker = new OpenFolderDialog { Title = "选择已有雪烬工作区" };
            if (picker.ShowDialog(this) != true) return Task.CompletedTask;
            if (!File.Exists(WorkspaceStartup.DatabasePath(picker.FolderName)))
                throw new FileNotFoundException("所选目录没有 Data/ember.db。");
            SwitchTo(picker.FolderName);
            return Task.CompletedTask;
        });
        Closing += (_, e) => { if (RequestedRoot is null) WaitUntilDone(e); };
    }

    private void SwitchTo(string root) { RequestedRoot = root; Close(); }

    internal static string? ChooseBackup(Window owner)
    {
        var picker = new OpenFileDialog { Title = "选择雪烬备份", Filter = "雪烬 ZIP 备份 (*.zip)|*.zip" };
        return picker.ShowDialog(owner) == true ? picker.FileName : null;
    }

    internal static string? ChooseRecoveryFolder(Window owner)
    {
        var picker = new OpenFolderDialog { Title = "选择一个尚无 Data 目录的本机工作区" };
        return picker.ShowDialog(owner) == true ? picker.FolderName : null;
    }
}

internal sealed class OllamaModelWindow : WorkspaceWindow
{
    private sealed record Model(string Label, string Value);
    private readonly ComboBox choices;

    public OllamaModelWindow(Window owner, string[] models, string configured, string status)
        : base("本机 Ollama 模型", owner)
    {
        AddPath(new TextBlock { Text = status });
        var values = new List<Model> { new("停用自动摘要", "") };
        values.AddRange(models.Select(model => new Model(model, model)));
        if (configured.Length > 0 && !models.Contains(configured, StringComparer.Ordinal))
            values.Add(new Model(configured + "（当前不可用）", configured));
        choices = new ComboBox
        {
            ItemsSource = values, DisplayMemberPath = nameof(Model.Label),
            SelectedValuePath = nameof(Model.Value), SelectedValue = configured,
            MinHeight = 32, Margin = new Thickness(0, 2, 0, 8)
        };
        AutomationProperties.SetName(choices, "摘要模型");
        Body.Children.Add(choices);
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 0, 7, 0) };
        var save = new Button { Content = "确定", IsDefault = true };
        cancel.SetResourceReference(StyleProperty, "CompactButton");
        save.SetResourceReference(StyleProperty, "CompactPrimaryButton");
        save.Click += (_, _) => DialogResult = true;
        footer.Children.Add(cancel);
        footer.Children.Add(save);
        Body.Children.Add(footer);
    }

    public string Selection => choices.SelectedValue as string ?? "";
}
