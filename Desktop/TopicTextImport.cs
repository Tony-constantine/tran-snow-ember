
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;

namespace TranSnowEmber;

internal sealed record TopicTextDocument(string Topic, IReadOnlyList<TopicLinkEntry> Links);

internal static partial class TopicTextImport
{
    private const int MaximumBytes = 2 * 1024 * 1024;
    private const int MaximumLinks = 1000;

    [GeneratedRegex("""https?://[^\s<>"“”‘’（）【】　]+""", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex LinkPattern();

    [GeneratedRegex(@"^\s*(?:(?:\d+)[、.)．：:]\s*|[-*•]\s*)", RegexOptions.CultureInvariant)]
    private static partial Regex ListPrefix();

    [GeneratedRegex(@"[（(][^）)]*[@＠][^）)]*[）)]", RegexOptions.CultureInvariant)]
    private static partial Regex AddressInHeading();

    public static TopicTextDocument Read(string path)
    {
        var file = new FileInfo(path);
        if (file.Length > MaximumBytes) throw new InvalidDataException("TXT 文件最多 2 MiB。");
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > MaximumBytes) throw new InvalidDataException("TXT 文件最多 2 MiB。");
        var bytes = new byte[(int)stream.Length];
        stream.ReadExactly(bytes);
        var text = Decode(bytes);
        return Parse(Path.GetFileNameWithoutExtension(path), text);
    }

    private static string Decode(byte[] bytes)
    {
        try
        {
            using var input = new MemoryStream(bytes);
            using var reader = new StreamReader(input, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: true);
            return reader.ReadToEnd();
        }
        catch (DecoderFallbackException)
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            try
            {
                return Encoding.GetEncoding(54936, EncoderFallback.ExceptionFallback, DecoderFallback.ExceptionFallback).GetString(bytes);
            }
            catch (DecoderFallbackException error)
            {
                throw new InvalidDataException("无法读取 TXT 编码，请将文件另存为 UTF-8。", error);
            }
        }
    }

    public static TopicTextDocument Parse(string topic, string text)
    {
        var links = new List<TopicLinkEntry>();
        var section = "";
        var parents = new List<(int Indent, string Title)>();
        using var lines = new StringReader(text);
        while (lines.ReadLine() is { } raw)
        {
            var line = raw.Trim();
            if (line.Length == 0) continue;
            var matches = LinkPattern().Matches(line);
            if (matches.Count == 0)
            {
                if (line.EndsWith(':') || line.EndsWith('：'))
                {
                    section = AddressInHeading().Replace(line.TrimEnd(':', '：'), "").Trim();
                    if (section.EndsWith("（）", StringComparison.Ordinal) || section.EndsWith("()", StringComparison.Ordinal))
                        section = section[..^2].TrimEnd();
                    parents.Clear();
                }
                continue;
            }

            var indent = raw.TakeWhile(char.IsWhiteSpace).Sum(value => value == '\t' ? 4 : 1);
            while (parents.Count > 0 && parents[^1].Indent >= indent) parents.RemoveAt(parents.Count - 1);
            var group = string.Join(" / ", new[] { section }.Concat(parents.Select(parent => parent.Title))
                .Where(value => value.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase));
            var from = 0;
            string? lineTitle = null;
            foreach (Match match in matches)
            {
                var address = match.Value.TrimEnd('。', '，', '；', '、', '.', ',', ';');
                var title = ListPrefix().Replace(line[from..match.Index], "").Trim().TrimEnd(':', '：').Trim();
                from = match.Index + match.Length;
                if (!Uri.TryCreate(address, UriKind.Absolute, out var url) || url.Scheme is not ("http" or "https") ||
                    url.Host.Length == 0 || url.UserInfo.Length != 0) continue;
                lineTitle ??= title.Length > 0 ? title : null;
                links.Add(new TopicLinkEntry(title.Length == 0 ? FallbackTitle(url) : title, address, group));
                if (links.Count > MaximumLinks) throw new InvalidDataException("一次最多导入 1,000 个链接。");
            }
            if (lineTitle is not null) parents.Add((indent, lineTitle));
        }
        if (links.Count == 0) throw new InvalidDataException("TXT 中没有找到可导入的网页链接。");
        return new(topic.Trim(), links);
    }

    private static string FallbackTitle(Uri url) =>
        url.IdnHost is "chatgpt.com" or "chat.openai.com" ? "ChatGPT 对话" : url.IdnHost;
}

internal sealed class CaptureTopicWindow : WorkspaceWindow
{
    private readonly ComboBox topics;

    public CaptureTopicWindow(Window? owner, IEnumerable<string> available, string? active, string? sourceTitle)
        : base("选择收录知识点", owner)
    {
        Topmost = true;
        var isForCurrentSource = !string.IsNullOrWhiteSpace(sourceTitle);
        if (isForCurrentSource)
            AddPath(new TextBlock { Text = "将这份资料归入知识点 · " + sourceTitle });
        topics = new ComboBox
        {
            ItemsSource = available, IsEditable = true, IsTextSearchEnabled = false,
            Text = active ?? "", MinHeight = 34, Margin = new Thickness(0, 2, 0, 12)
        };
        AutomationProperties.SetName(topics, "输入或选择知识点");
        Body.Children.Add(new TextBlock { Text = "输入新知识点，或从已有知识点中选择" });
        Body.Children.Add(topics);
        AddConfirmation(this, Body, isForCurrentSource ? "收录到此知识点" : "用于下次收录",
            () => TryUseTopic(topics.Text));
        Loaded += (_, _) => topics.Focus();
    }

    public string Topic { get; private set; } = "";

    private bool TryUseTopic(string value)
    {
        if (!TryTopic(value, out var topic))
        {
            Report("请输入 1–100 个字符的知识点名称。", true);
            topics.Focus();
            return false;
        }
        Topic = topic;
        return true;
    }

    internal static bool TryTopic(string value, out string topic)
    {
        topic = value.Trim();
        return topic.Length is > 0 and <= 100 && !topic.Any(char.IsControl);
    }

    internal static void AddConfirmation(Window window, Panel parent, string label, Func<bool> accept)
    {
        var footer = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var cancel = new Button { Content = "取消", IsCancel = true, Margin = new Thickness(0, 0, 7, 0) };
        var confirm = new Button { Content = label, IsDefault = true };
        cancel.SetResourceReference(FrameworkElement.StyleProperty, "CompactButton");
        confirm.SetResourceReference(FrameworkElement.StyleProperty, "CompactPrimaryButton");
        confirm.Click += (_, _) => { if (accept()) window.DialogResult = true; };
        footer.Children.Add(cancel);
        footer.Children.Add(confirm);
        parent.Children.Add(footer);
    }
}

internal sealed class TopicTextPreviewWindow : WorkspaceWindow
{
    private sealed record PreviewRow(string Display, string Source);
    private readonly TextBox topic;

    public TopicTextPreviewWindow(Window owner, TopicTextDocument document) : base("导入知识点 TXT", owner)
    {
        AddPath(new TextBlock { Text = "文件名已用作知识点。点选下方条目可以核对来源和分组。" });
        Body.Children.Add(new TextBlock { Text = "知识点" });
        topic = new TextBox { Text = document.Topic, MaxLength = 100, MinHeight = 32, Margin = new Thickness(0, 3, 0, 10) };
        AutomationProperties.SetName(topic, "要导入的知识点");
        Body.Children.Add(topic);
        var preview = new ListBox
        {
            ItemsSource = document.Links.Select(link => new PreviewRow(
                (link.Group.Length == 0 ? "" : $"[{link.Group}] ") + link.Title, link.Url)),
            DisplayMemberPath = "Display", Height = 255, Margin = new Thickness(0, 3, 0, 10)
        };
        AutomationProperties.SetName(preview, "链接预览");
        var details = new TextBlock { TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 9) };
        details.SetResourceReference(TextBlock.ForegroundProperty, "EmberMuted");
        preview.SelectionChanged += (_, _) =>
            details.Text = (preview.SelectedItem as PreviewRow)?.Source ?? "";
        Body.Children.Add(preview);
        Body.Children.Add(details);
        CaptureTopicWindow.AddConfirmation(this, Body, $"导入 {document.Links.Count} 条链接", () =>
        {
            if (CaptureTopicWindow.TryTopic(topic.Text, out _)) return true;
            Report("请输入有效的知识点名称。", true);
            return false;
        });
    }

    public string Topic => topic.Text.Trim();
}
