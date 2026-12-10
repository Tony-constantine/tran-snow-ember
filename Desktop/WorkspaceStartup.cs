using System.IO;
using System.Text.Json;
using System.Windows;
using Microsoft.Win32;

namespace TranSnowEmber;

internal static class WorkspaceStartup
{
    private static string SelectionFile => Path.Combine(AppContext.BaseDirectory, "machine.json");

    private static string LegacySelectionFile => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "TranSnowEmber", "machine.json");

    internal static bool IsDataError(Exception error) =>
        error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException;

    internal static LibraryStore? Open(string? rootOverride, bool create)
    {
        if (rootOverride is not null)
        {
            var root = LibraryStore.ResolveWorkspaceRoot(rootOverride);
            return new LibraryStore(root, requireExisting: !create);
        }

        var explicitRoot = Environment.GetEnvironmentVariable("TRANSNOW_EMBER_DATA_DIR");
        string? remembered = null;
        bool fromLegacySelection = false;
        if (explicitRoot is null)
        {
            try
            {
                remembered = ReadSelection(SelectionFile);
                if (remembered is null && !File.Exists(DatabasePath(AppContext.BaseDirectory)))
                {
                    remembered = ReadSelection(LegacySelectionFile);
                    fromLegacySelection = remembered is not null;
                }
            }
            catch (Exception error) when (IsDataError(error))
            {
                if (MessageBox.Show("无法读取工作区选择。要手动定位资料库吗？\n"+error.Message,
                    "雪烬", MessageBoxButton.OKCancel, MessageBoxImage.Warning) != MessageBoxResult.OK) return null;
                return LocateExisting();
            }
        }

        var workspace = LibraryStore.ResolveWorkspaceRoot(explicitRoot ?? remembered);
        if (File.Exists(DatabasePath(workspace)) || remembered is not null)
        {
            while (true)
            {
                try
                {
                    var store = new LibraryStore(workspace, requireExisting: true);
                    if (fromLegacySelection)
                    {
                        // An installed, read-only application can still open its old workspace.
                        // The legacy selection itself is never modified.
                        try { SaveSelection(store.WorkspaceRoot); }
                        catch (IOException) { }
                    }
                    return store;
                }
                catch (Exception error) when (IsDataError(error))
                {
                    var message = $"无法打开工作区。\n{workspace}\n\n{error.Message}\n\n选择「是」重试，「否」重新选择，「取消」退出。";
                    var choice = MessageBox.Show(message, "雪烬", MessageBoxButton.YesNoCancel, MessageBoxImage.Error);
                    if (choice == MessageBoxResult.Yes) continue;
                    return choice == MessageBoxResult.No ? LocateExisting(explicitRoot is null) : null;
                }
            }
        }

        return new WorkspaceSetupWindow(workspace, explicitRoot is null).Open();
    }

    private static LibraryStore? LocateExisting(bool remember = true)
    {
        var picker = new OpenFolderDialog { Title = "选择包含 Data/ember.db 的工作区" };
        if (picker.ShowDialog() != true) return null;
        var store = new LibraryStore(picker.FolderName, requireExisting: true);
        try
        {
            if (remember) SaveSelection(store.WorkspaceRoot);
            return store;
        }
        catch
        {
            store.Dispose();
            throw;
        }
    }

    internal static string DatabasePath(string root) => Path.Combine(root, "Data", "ember.db");

    private static string? ReadSelection(string path)
    {
        try
        {
            using var file = File.OpenRead(path);
            var selection = JsonSerializer.Deserialize<MachineSelection>(file);
            if (string.IsNullOrWhiteSpace(selection?.WorkspaceRoot) || !Path.IsPathFullyQualified(selection.WorkspaceRoot))
                throw new InvalidDataException("工作区配置中的目录无效。");
            return selection.WorkspaceRoot;
        }
        catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
        {
            return null;
        }
    }

    internal static void SaveSelection(string root)
    {
        var path = SelectionFile;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, new MachineSelection(root));
                file.Flush(true);
            }
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"无法在程序目录保存工作区选择。请将雪烬放到可写目录后重试。\n{path}\n{error.Message}", error);
        }
        finally
        {
            try { File.Delete(temp); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }

    internal static string? ChooseLegacy(Window window)
    {
        var preferred = LibraryStore.LegacyRecordsPath;
        var picker = new OpenFileDialog { Title = "选择桌面原型记录", Filter = "旧版桌面记录 (*.json)|*.json" };
        if (File.Exists(preferred))
        {
            picker.InitialDirectory = Path.GetDirectoryName(preferred);
            picker.FileName = Path.GetFileName(preferred);
        }
        return picker.ShowDialog(window) == true ? picker.FileName : null;
    }

    internal static bool ConfirmImport(Window window, LegacyImportPreview preview)
    {
        var description = $"可新增 {preview.NewCount} 条，已导入 {preview.ExistingCount} 条，冲突 {preview.ConflictCount} 条。\n" +
            $"共 {preview.PaperCount} 篇论文、{preview.ReviewFirstCount} 条复习优先记录。";
        if (preview.Issues.Count > 0)
        {
            description += "\n\n导入问题（最多显示 8 条）\n" +
                string.Join("\n", preview.Issues.Take(8).Select(issue =>
                    $"第 {issue.RowNumber} 行 · {IssueLabel(issue.Code)}" +
                    (issue.RelatedLegacyId is null ? "" : " · " + issue.RelatedLegacyId)));
        }
        description += preview.ErrorCount == 0
            ? "\n\n确认导入以上记录？"
            : "\n\n确认只导入有效记录并跳过已报告的问题？";
        return MessageBox.Show(window, description, "预览旧版记录", MessageBoxButton.OKCancel,
            MessageBoxImage.Information, MessageBoxResult.Cancel) == MessageBoxResult.OK;
    }

    private static string IssueLabel(string code) => code switch
    {
        "self-paper" => "资料指向自身",
        "missing-paper" => "找不到关联论文",
        "invalid-paper-kind" => "关联目标不是论文",
        "invalid-row" => "记录格式无效",
        "missing-id" => "缺少记录 ID",
        "duplicate-field" => "字段重复",
        "missing-title" => "缺少标题",
        "invalid-kind" => "资料类型无效",
        "invalid-created" => "收录时间无效",
        "invalid-list" => "标签或论文关联格式无效",
        "invalid-text" => "文字字段无效",
        "invalid-review-first" => "复习优先标记无效",
        "invalid-url" => "原始链接只作为文字导入",
        _ => code
    };

    private sealed record MachineSelection(string WorkspaceRoot);
}
