using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;

namespace TranSnowEmber;

internal static class LocalDocuments
{
    private static readonly string[] Extensions = [".doc", ".docx", ".pdf", ".md", ".markdown"];
    internal static bool Supported(string? path) => !string.IsNullOrWhiteSpace(path) &&
        Regex.IsMatch(path, @"^[A-Za-z]:\\") && path.IndexOf(':', 2) < 0 &&
        path.IndexOfAny(Path.GetInvalidPathChars()) < 0 &&
        Extensions.Contains(Path.GetExtension(path), StringComparer.OrdinalIgnoreCase);

    internal static string[] Pick(Window? owner, bool multiple)
    {
        var dialog = new OpenFileDialog
        {
            Title = "关联本地文件", Multiselect = multiple, CheckFileExists = true,
            Filter = "Word、PDF、Markdown|*.doc;*.docx;*.pdf;*.md;*.markdown|Word|*.doc;*.docx|PDF|*.pdf|Markdown|*.md;*.markdown"
        };
        if ((owner == null ? dialog.ShowDialog() : dialog.ShowDialog(owner)) != true) return [];
        return dialog.FileNames.Where(Supported).ToArray();
    }

    internal static string? FromCaption(string caption)
    {
        var value = caption.Trim(' ', '*', '"');
        if (Uri.TryCreate(value,UriKind.Absolute,out var uri) && uri.IsFile && !uri.IsUnc) value = uri.LocalPath;
        return Supported(value) && File.Exists(value) ? value : null;
    }

    internal static IEnumerable<ForegroundTarget> ExpandCandidates(ForegroundTarget target)
    {
        if (target.Application=="YiYang" && target.FilePath==null)
        {
            // The Electron frame only reports "yiyang-suite". Never infer the active
            // document from recency. Read paths only after an explicit capture action.
            foreach (var path in RecentYiYang())
                yield return target with { FilePath=path, DocumentIdentity="local:"+path,
                    Title=Path.GetFileName(path), Kind="note", RequiresConfirmation=true };
        }
        yield return target;
    }

    private static string[] RecentYiYang()
    {
        var file=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "yiyang-suite","storage","recentDocuments.json");
        try
        {
            using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.ReadWrite|FileShare.Delete);
            if(input.Length>512000) return [];
            var paths=System.Text.Json.JsonSerializer.Deserialize<string[]>(input) ?? [];
            return paths.Where(p=>Supported(p) && File.Exists(p)).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray();
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { return []; }
    }

    internal static void Open(string path)
    {
        if (!Supported(path) || !File.Exists(path))
            throw new IOException("文件已移动或不可用，请在编辑中重新关联。");
        Process.Start(new ProcessStartInfo(path) { UseShellExecute=true, Verb="open" });
    }

    // Read only the path for the identified Word window, never its editable text.
    internal static string? WordPath(nint handle)
    {
        string? path = null;
        EnumChildWindows(handle, (child, _) =>
        {
            var name = new StringBuilder(64);
            if (GetClassName(child, name, name.Capacity) == 0 || name.ToString() != "_WwG") return true;
            Guid dispatch = new("00020400-0000-0000-C000-000000000046");
            if (AccessibleObjectFromWindow(child, 0xFFFFFFF0, ref dispatch, out var window) != 0 || window == null) return true;
            object? document = null;
            try
            {
                document = ((dynamic)window).Document;
                path = FromCaption((string)((dynamic)document).FullName);
            }
            catch (Exception ex) when (ex is COMException or Microsoft.CSharp.RuntimeBinder.RuntimeBinderException or InvalidCastException) { }
            finally
            {
                if (document != null && Marshal.IsComObject(document)) Marshal.ReleaseComObject(document);
                if (Marshal.IsComObject(window)) Marshal.ReleaseComObject(window);
            }
            return path == null;
        },0);
        return path;
    }

    private delegate bool Callback(nint window, nint param);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, Callback callback, nint param);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder buffer, int length);
    [DllImport("oleacc.dll")] private static extern int AccessibleObjectFromWindow(nint hwnd, uint id, ref Guid iid,
        [MarshalAs(UnmanagedType.IDispatch)] out object? window);
}

public partial class MainWindow
{
    private void LocalDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        e.Effects=DragDropEffects.Link;
        e.Handled=true;
    }

    private void LocalDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths) return;
        e.Handled=true;
        var files=paths.Where(p=>LocalDocuments.Supported(p) && File.Exists(p)).ToArray();
        if(files.Length!=paths.Length) MessageBox.Show(this,"仅支持 Word、PDF 和 Markdown 文件，已跳过其他项目。","收录笔记");
        if(files.Length>0) Dispatcher.InvokeAsync(()=>EditWithFiles(null,files));
    }

    private async void QuickSource_Click(object sender,RoutedEventArgs e)
    {
        if (kind!="note") { Card_Click(sender,e); return; }
        QuickCapture.IsEnabled=false;
        try
        {
            var docs=await Task.Run(ForegroundCapture.OpenDocuments);
            if(!IsVisible || !IsEnabled) return;
            if(docs.Length>0)
            {
                var pick=new ForegroundTarget(0,0,"本地","浏览文件…",null,"note",null);
                var selected=new CaptureTargetWindow(this,[..docs,pick]).Choose();
                if(selected==null) return;
                if(selected.FilePath is { } path && File.Exists(path)) { EditWithFiles(null,[path]); return; }
            }
            var files=LocalDocuments.Pick(this,true);
            if(files.Length>0) EditWithFiles(null,files);
        }
        catch(Exception error) { MessageBox.Show(this,error.Message,"无法选择文件"); }
        finally { QuickCapture.IsEnabled=true; }
    }

    private void OpenFile_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not FrameworkElement { Tag: string path }) return;
        try
        {
            LocalDocuments.Open(path);
        }
        catch (Exception error) { MessageBox.Show(this, error.Message, "无法打开本地文件"); }
    }

    private void FileEditor(Window editor, StackPanel form, StudyRecord record, TextBox title, string[]? initialFiles)
    {
        var tools = new WrapPanel { Margin = new Thickness(0,8,0,2) };
        var pick = new Button { Content = "＋ 本地文件", ToolTip="可多选，也可以拖入 Word、PDF 和 Markdown 文件", Style = buttonStyle };
        var opened = new Button { Content = "从已打开的文档选择", Style = (Style)FindResource("QuietButton") };
        tools.Children.Add(pick);
        tools.Children.Add(opened);
        form.Children.Add(tools);
        var list = new StackPanel();
        form.Children.Add(list);
        var hint = new TextBlock { Text="仅关联路径，移除不会删除原文件。", FontSize=12, Margin=new Thickness(0,3,0,2) };
        hint.SetResourceReference(TextBlock.ForegroundProperty,"EmberMuted");
        form.Children.Add(hint);
        editor.AllowDrop = true;
        editor.PreviewDragOver += (_,e) =>
        {
            if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
            e.Effects = DragDropEffects.Link;
            e.Handled = true;
        };
        editor.PreviewDrop += (_,e) =>
        {
            if (e.Data.GetData(DataFormats.FileDrop) is not string[] files) return;
            e.Handled = true;
            var paths = files.Where(p=>LocalDocuments.Supported(p) && File.Exists(p)).ToArray();
            Add(paths);
            if (paths.Length != files.Length)
                MessageBox.Show(editor,"仅支持本地 Word、PDF 和 Markdown 文件。未支持的项目已跳过。","关联文件");
        };
        void Render()
        {
            hint.Visibility = record.LocalFiles.Count>0 ? Visibility.Visible : Visibility.Collapsed;
            list.Children.Clear();
            foreach (var path in record.LocalFiles)
            {
                var line = new DockPanel();
                var remove = new Button { Content = "移除", ToolTip = "仅解除关联，保留原文件", Style = (Style)FindResource("QuietButton") };
                remove.Click += (_,_) => { record.LocalFiles.Remove(path); Render(); };
                DockPanel.SetDock(remove,Dock.Right);
                line.Children.Add(remove);
                line.Children.Add(new TextBlock { Text = Path.GetFileName(path), ToolTip = path,
                    TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center });
                list.Children.Add(line);
            }
        }
        void Add(IEnumerable<string> paths)
        {
            foreach (var path in paths)
            {
                if (!record.LocalFiles.Contains(path, StringComparer.OrdinalIgnoreCase)) record.LocalFiles.Add(path);
                if (string.IsNullOrWhiteSpace(title.Text)) title.Text = Path.GetFileNameWithoutExtension(path);
            }
            Render();
        }
        pick.Click += (_,_) => Add(LocalDocuments.Pick(editor,true));
        opened.Click += async (_,_) =>
        {
            opened.IsEnabled = false;
            try
            {
                var windows = await Task.Run(ForegroundCapture.OpenDocuments);
                if (!editor.IsVisible) return;
                if (windows.Length == 0) { Add(LocalDocuments.Pick(editor,true)); return; }
                var target = new CaptureTargetWindow(editor, windows).Choose();
                if (target != null) Add(target.FilePath is { } path ? [path] : LocalDocuments.Pick(editor,false));
            }
            catch (Exception error) { MessageBox.Show(editor,error.Message,"无法读取窗口"); }
            finally { opened.IsEnabled = true; }
        };
        if (initialFiles != null) Add(initialFiles); else Render();
    }
}
