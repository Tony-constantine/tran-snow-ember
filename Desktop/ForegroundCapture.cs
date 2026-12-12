using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Automation;

namespace TranSnowEmber;

internal sealed record ForegroundTarget(nint Handle, int ProcessId, string Application, string Title, string? Url,
    string Kind, string? DocumentIdentity)
{
    internal bool RequiresConfirmation { get; init; }
    internal string? FilePath { get; init; }
    internal string WindowCaption { get; init; } = "";
    internal string? ActiveDocumentToken { get; init; }
    internal bool InputFocused { get; init; }
    internal bool RestrictedDocument { get; init; }
    public bool AmbiguousContent { get; init; }
}

internal sealed record ForegroundObservation(nint ForegroundWindow, ForegroundTarget? ActiveTarget,
    IReadOnlyList<ForegroundTarget> Candidates)
{
    public bool IsAmbiguous => ActiveTarget is null && (Candidates.Count > 1 || Candidates.Any(t=>t.RequiresConfirmation));
}

internal sealed record ForegroundContent(ForegroundTarget Target, string Scope, string? Text, string? Status);

/// <summary>
/// A passive reader for targets known to expose browser chrome or a document surface.
/// Run Observe and Extract on a worker thread; only the foreground HWND lookup is needed synchronously.
/// </summary>
internal static class ForegroundCapture
{
    private const int MaximumCandidates = 8;
    private const int MaximumChromeNodes = 350;
    private const int MaximumTextNodes = 700;
    private const int MaximumSelection = 12_000;
    private const int MaximumText = 20_000;
    private const int MaximumUrl = 4_096;

    private enum Surface { Chromium, Firefox, Ai, Document, Local }

    private sealed record App(string Name, Surface Surface, string Kind);
    private sealed record NativeWindow(nint Handle, int ProcessId, App App, string Caption);
    private sealed record Focus(AutomationElement? Document, bool Input);
    private sealed record VisibleDocument(AutomationElement Element, string Token);
    private sealed record Presentation(ForegroundTarget Target, AutomationElement? Document);

    private static readonly Dictionary<string, App> Applications = new(StringComparer.OrdinalIgnoreCase)
    {
        ["chrome"] = new("Google Chrome", Surface.Chromium, "web"),
        ["msedge"] = new("Microsoft Edge", Surface.Chromium, "web"),
        ["firefox"] = new("Mozilla Firefox", Surface.Firefox, "web"),
        ["brave"] = new("Brave", Surface.Chromium, "web"),
        ["vivaldi"] = new("Vivaldi", Surface.Chromium, "web"),
        ["opera"] = new("Opera", Surface.Chromium, "web"),
        ["ChatGPT"] = new("ChatGPT", Surface.Ai, "ai"),
        ["Claude"] = new("Claude", Surface.Ai, "ai"),
        ["Copilot"] = new("Microsoft Copilot", Surface.Ai, "ai"),
        ["Microsoft.Copilot"] = new("Microsoft Copilot", Surface.Ai, "ai"),
        ["Perplexity"] = new("Perplexity", Surface.Ai, "ai"),
        ["WINWORD"] = new("Word", Surface.Local, "note"),
        ["eo2suite"] = new("YiYang", Surface.Local, "note"),
        ["wps"] = new("WPS", Surface.Local, "note"),
        ["wpspdf"] = new("WPS PDF", Surface.Local, "note"),
        ["notepad++"] = new("Notepad++", Surface.Local, "note"),
        ["Cursor"] = new("Cursor", Surface.Local, "note"),
        ["MarkText"] = new("MarkText", Surface.Local, "note"),
        ["Typora"] = new("Typora", Surface.Local, "note"),
        ["Obsidian"] = new("Obsidian", Surface.Local, "note"),
        ["Code"] = new("Visual Studio Code", Surface.Local, "note"),
        ["notepad"] = new("Notepad", Surface.Local, "note"),
        ["zotero"] = new("Zotero", Surface.Document, "paper"),
        ["Acrobat"] = new("Adobe Acrobat", Surface.Document, "paper"),
        ["AcroRd32"] = new("Adobe Acrobat Reader", Surface.Document, "paper"),
        ["SumatraPDF"] = new("SumatraPDF", Surface.Document, "paper")
    };

    private static readonly HashSet<string> AiHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "chatgpt.com", "chat.openai.com", "claude.ai", "gemini.google.com", "copilot.microsoft.com",
        "perplexity.ai", "www.perplexity.ai", "chat.deepseek.com", "www.kimi.com", "kimi.com"
    };

    private static readonly HashSet<string> AddressNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "Address and search bar", "Address bar", "Search or enter address", "地址和搜索栏", "地址栏", "搜索或输入地址"
    };

    public static nint GetForegroundWindowHandle() => TopLevel(GetForegroundWindow());
    public static bool IsOwnWindow(nint handle) => handle != 0 && ProcessId(handle) == Environment.ProcessId;

    public static ForegroundObservation Observe(nint preferredWindow = 0)
    {
        var foreground = GetForegroundWindowHandle();
        var preferred = TopLevel(preferredWindow);
        var active = ReadNative(preferred);
        if (active == null)
        {
            // A trigger can race with closing or minimizing its original window. Do not
            // substitute a newly focused app if the original handle is no longer eligible.
            if (preferredWindow != 0 && !IsOwnWindow(preferredWindow) && preferred != foreground)
                return new(foreground, null, []);
            active = ReadNative(foreground);
        }
        if (active != null)
        {
            var targets = Targets(active);
            if (active.App.Name == "Zotero")
            {
                var extra = new List<NativeWindow>();
                EnumWindows((handle, _) =>
                {
                    if (handle != active.Handle && ProcessId(handle)==active.ProcessId &&
                        ReadNative(handle) is { App.Name: "Zotero" } peer) extra.Add(peer);
                    return true;
                },0);
                targets = targets.Concat(extra.SelectMany(Targets))
                    .OrderBy(t=>t.RequiresConfirmation)
                    .DistinctBy(t=>t.DocumentIdentity ?? t.Handle.ToString()).ToArray();
            }
            return new(foreground, targets.Length == 1 && !targets[0].RequiresConfirmation ? targets[0] : null, targets);
        }

        var windows = new List<NativeWindow>();
        EnumWindows((handle, _) =>
        {
            if (ReadNative(handle) is { } window) windows.Add(window);
            return windows.Count < MaximumCandidates;
        }, 0);
        return new(foreground, null, windows.SelectMany(Targets).DistinctBy(t => t.DocumentIdentity ?? t.Handle.ToString()).ToArray());
    }

    internal static ForegroundObservation ForCapture(nint preferred)
    {
        var observed=Observe(preferred);
        if (observed.ActiveTarget!=null) return observed;
        return observed with { Candidates=observed.Candidates.SelectMany(LocalDocuments.ExpandCandidates)
            .DistinctBy(t=>t.DocumentIdentity ?? t.Handle.ToString(),StringComparer.OrdinalIgnoreCase).ToArray() };
    }

    internal static ForegroundObservation ZoteroPapers()
    {
        var windows = new List<NativeWindow>();
        EnumWindows((handle, _) =>
        {
            if (ReadNative(handle) is { App.Name: "Zotero" } window) windows.Add(window);
            return true;
        },0);
        var session = ZoteroReader.Resolve(new(0,0,"Zotero","Zotero",null,"paper",null),[]);
        var candidates = windows.SelectMany(Targets).Concat(session)
            .OrderBy(t=>t.RequiresConfirmation).DistinctBy(t=>t.DocumentIdentity)
            .Select(t=>t with { RequiresConfirmation=true }).ToArray();
        return new(0,null,candidates);
    }

    internal static ForegroundTarget[] OpenDocuments()
    {
        var windows = new List<NativeWindow>();
        EnumWindows((handle, _) =>
        {
            if (ReadNative(handle, includeMinimized:true) is { } window && window.App.Name != "Zotero" &&
                (window.App.Surface is Surface.Document or Surface.Local ||
                 window.App.Surface is Surface.Chromium or Surface.Firefox &&
                    System.Text.RegularExpressions.Regex.IsMatch(window.Caption,@"(?i)\.(pdf|md|markdown|docx?)(\s|$)"))) windows.Add(window);
            return windows.Count < 24;
        },0);
        return windows.SelectMany(Targets).SelectMany(LocalDocuments.ExpandCandidates).Where(t=>t.Url==null && (t.FilePath!=null || t.Kind is "paper" or "note")).ToArray();
    }

    private static ForegroundTarget[] Targets(NativeWindow window)
    {
        if (window.App.Surface is not (Surface.Document or Surface.Local))
            return [ReadPresentation(window).Target];
        var name = window.App.Name;
        var title = CleanTitle(window.Caption,name);
        var target = new ForegroundTarget(window.Handle,window.ProcessId,name,title,null,window.App.Kind,null)
            { WindowCaption = window.Caption };
        if (name=="Zotero")
        {
            var labels = new List<string>();
            try
            {
                var root=AutomationElement.FromHandle(window.Handle);
                foreach(var node in Descendants(root,350,Stopwatch.StartNew(),200,
                    item=>item.Current.ControlType!=ControlType.Document && item.Current.ControlType!=ControlType.DataGrid))
                {
                    var info=node.Current;
                    if (info.ControlType==ControlType.TabItem && !info.IsPassword &&
                        !string.IsNullOrWhiteSpace(info.Name)) labels.Add(info.Name);
                }
            }
            catch(Exception ex) when(IsAutomationError(ex)) { }
            if (!labels.Any() && title!="Zotero") labels.Add(title);
            var papers=ZoteroReader.Resolve(target,labels);
            return papers;
        }
        if (name=="YiYang")
            return [target with { Title="选择其他本地文件…", RequiresConfirmation=true }];
        if ((name is "Visual Studio Code" or "Notepad" or "Notepad++" or "Cursor" or "WPS") &&
            !System.Text.RegularExpressions.Regex.IsMatch(title,@"(?i)\.(md|markdown|pdf|docx?)(\s|$)")) return [];
        var path = name=="Word" ? LocalDocuments.WordPath(window.Handle) : LocalDocuments.FromCaption(title);
        if(path==null)
        {
            try
            {
                var root=AutomationElement.FromHandle(window.Handle);
                foreach(var node in Descendants(root,160,Stopwatch.StartNew(),120,
                    item=>item.Current.ControlType!=ControlType.Document && item.Current.ControlType!=ControlType.Edit))
                {
                    var info=node.Current;
                    if(info.ControlType!=ControlType.TabItem || !node.TryGetCurrentPattern(SelectionItemPattern.Pattern,out var state)
                        || state is not SelectionItemPattern tab || !tab.Current.IsSelected) continue;
                    path=LocalDocuments.FromCaption(info.HelpText) ?? LocalDocuments.FromCaption(info.Name);
                    if (path!=null) break;
                }
            }
            catch(Exception ex) when(IsAutomationError(ex)) { }
        }
        if(path!=null)
            return [target with { FilePath=path, Title=System.IO.Path.GetFileNameWithoutExtension(path),
                DocumentIdentity="local:"+path, Kind="note" }];
        return [target with { Kind="note", RequiresConfirmation=true }];
    }

    public static ForegroundContent Extract(ForegroundTarget target)
    {
        if (target.Handle==0 && target.Application=="Zotero" && target.RequiresConfirmation &&
            ZoteroReader.OpenLink(target.DocumentIdentity)!=null)
            return ZoteroReader.Resolve(target,[]).Any(t=>t.DocumentIdentity==target.DocumentIdentity)
                ? ZoteroReader.Extract(target) : Blocked(target,"论文标签已变化，请重新选择。");
        if (ReadNative(target.Handle) is not { } native || native.ProcessId != target.ProcessId)
            return Blocked(target, "原窗口已关闭、最小化或不可读取，可手动粘贴。");

        if (ZoteroReader.OpenLink(target.DocumentIdentity)!=null)
        {
            if (native.App.Name!="Zotero" || !Targets(native).Any(t=>t.DocumentIdentity==target.DocumentIdentity &&
                (!t.RequiresConfirmation || target.RequiresConfirmation)))
                return Blocked(target, "论文标签已变化，请重新选择。");
            return ZoteroReader.Extract(target);
        }
        if (target.FilePath is { } path)
        {
            if (native.Caption!=target.WindowCaption || !LocalDocuments.Supported(path) || !System.IO.File.Exists(path) ||
                !target.RequiresConfirmation && !Targets(native).Any(t=>string.Equals(path,t.FilePath,StringComparison.OrdinalIgnoreCase)))
                return Blocked(target,"文档已变化或不可用，请重新选择。");
            return new(target,"link",null,null);
        }
        var current = ReadPresentation(native);
        if (!SameTarget(target, current.Target))
            return Blocked(target, "原窗口内容已切换，请重新选择后收录。");
        if (target.AmbiguousContent || current.Target.AmbiguousContent)
            return Blocked(target, "此窗口包含多个内容区域，请先点击要收录的区域。");
        if (target.RestrictedDocument || current.Target.RestrictedDocument)
            return Blocked(target, "当前为浏览器内部页面或受保护文档，可手动粘贴。");
        if (target.InputFocused || current.Target.InputFocused)
            return Blocked(target, "输入框或受保护内容不会被读取，可手动粘贴。");

        string? text = null;
        var scope = target.Url != null ? "link" : "unavailable";
        if (current.Document is { } document)
        {
            try
            {
                if (IsWholeDocumentEditable(document))
                    return Blocked(target, "可编辑文档不会从前台自动读取，可手动粘贴。");

                var (hasSelection, selection) = ReadSelection(document);
                if (hasSelection)
                {
                    if (selection is null)
                        return Blocked(target, "已检测到选区，但应用未提供可安全读取的文字。可复制选区后粘贴收录。");
                    text = selection;
                    scope = "selection";
                }
                else if (ReadDocumentText(document) is { } accessible)
                {
                    var cleaned = CaptureContentCleaner.CleanExcerpt(accessible, target.Url, target.Title);
                    if (cleaned.Length > 0)
                    {
                        text = cleaned;
                        scope = "accessible";
                    }
                }
            }
            catch (Exception error) when (IsAutomationError(error))
            {
                // A protected or disappearing provider is treated the same as missing text.
            }
        }

        if (ReadNative(target.Handle) is not { } finalNative || finalNative.ProcessId != target.ProcessId)
            return Blocked(target, "原窗口已关闭、最小化或不可读取，可手动粘贴。");
        var final = ReadPresentation(finalNative).Target;
        if (!SameTarget(target, final) || final.InputFocused || final.RestrictedDocument || final.AmbiguousContent)
            return Blocked(target, "原窗口内容或焦点已改变，请重新选择后收录。");

        return new(target, scope, text, scope switch
        {
            "link" => "已取得网址，窗口没有提供可读取的正文。",
            "unavailable" => "当前窗口没有提供可读取的内容，可手动粘贴。",
            _ => null
        });
    }

    private static ForegroundContent Blocked(ForegroundTarget target, string status) => new(target, "unavailable", null, status);

    private static bool SameTarget(ForegroundTarget expected, ForegroundTarget actual) =>
        expected.Handle == actual.Handle && expected.ProcessId == actual.ProcessId
        && (expected.WindowCaption == actual.WindowCaption || (expected.Url is not null && expected.Title == actual.Title))
        && expected.Url == actual.Url
        && expected.AmbiguousContent == actual.AmbiguousContent
        && expected.RestrictedDocument == actual.RestrictedDocument
        && expected.ActiveDocumentToken == actual.ActiveDocumentToken;

    private static Presentation ReadPresentation(NativeWindow window)
    {
        var title = CleanTitle(window.Caption, window.App.Name);
        var target = new ForegroundTarget(window.Handle, window.ProcessId, window.App.Name, title, null, window.App.Kind, null)
        {
            WindowCaption = window.Caption
        };

        try
        {
            var root = AutomationElement.FromHandle(window.Handle);
            var focus = ReadFocus(window.Handle, root);
            var document = focus.Document == null ? null : Visible(focus.Document);
            var documents = new List<VisibleDocument>(2);
            string? address = null;
            bool addressFound = false;
            bool addressFocused = false;
            bool browser = window.App.Surface is Surface.Chromium or Surface.Firefox;
            var budget = Stopwatch.StartNew();
            foreach (var node in Descendants(root, MaximumChromeNodes, budget, 180,
                node => node.Current.ControlType != ControlType.Document && !node.Current.IsOffscreen))
            {
                var info = node.Current;
                if (info.IsOffscreen || info.IsPassword) continue;
                if (info.ControlType == ControlType.Document && Visible(node) is { } visible)
                    documents.Add(visible);
                else if (browser && !addressFound && info.ControlType == ControlType.Edit && IsBrowserAddress(info))
                {
                    addressFound = true;
                    addressFocused = info.HasKeyboardFocus;
                    if (!addressFocused && node.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern)
                        && pattern is ValuePattern value)
                        address = value.Current.Value;
                }

                if (document == null && documents.Count > 1) break;
            }

            if (document == null && documents.Count == 1) document = documents[0];
            bool ambiguous = document == null && documents.Count > 1;
            string? documentUrl = null;
            if (document != null && !focus.Input && !addressFocused
                && window.App.Surface is Surface.Chromium or Surface.Ai
                && documents.Any(candidate => candidate.Token == document.Token))
                documentUrl = ReadChromiumDocumentAddress(document.Element);
            bool sameOuterDocument = document == null ||
                (documents.Count == 1 && documents[0].Token == document.Token);
            var exposedAddress = documentUrl ?? (sameOuterDocument ? address : null);
            bool restricted = IsRestrictedAddress(exposedAddress, documentUrl != null);
            var url = !ambiguous && !restricted && !addressFocused && exposedAddress != null ? HttpUrl(exposedAddress) : null;
            if (browser && !ambiguous && !addressFocused && !focus.Input &&
                exposedAddress?.StartsWith("file:///",StringComparison.OrdinalIgnoreCase)==true &&
                LocalDocuments.FromCaption(exposedAddress) is { } local)
                return new Presentation(target with { Title=System.IO.Path.GetFileNameWithoutExtension(local),
                    FilePath=local, DocumentIdentity="local:"+local, Kind="note" },null);
            var identity = url == null ? null : "url:" + url;
            target = target with
            {
                Title = CaptureContentCleaner.CleanTitle(ResolveDocumentTitle(document, title), url),
                Url = url,
                Kind = url != null && AiHosts.Contains(new Uri(url).Host) ? "ai" : target.Kind,
                DocumentIdentity = identity,
                ActiveDocumentToken = document?.Token,
                InputFocused = focus.Input || addressFocused,
                RestrictedDocument = restricted,
                AmbiguousContent = ambiguous
            };
            return new(target, document?.Element);
        }
        catch (Exception error) when (IsAutomationError(error))
        {
            return new(target, null);
        }
    }

    private static string ResolveDocumentTitle(VisibleDocument? document, string fallback)
    {
        var title = document?.Element.Current.Name?.Trim();
        if (string.IsNullOrWhiteSpace(title) || title is "Document" or "document" or "网页" or "文档" or "页面" ||
            (Uri.TryCreate(title, UriKind.Absolute, out var address) && address.Scheme is "http" or "https")) return fallback;
        return title.Length > 300 ? title[..300] : title;
    }

    private static string CleanTitle(string caption, string app)
    {
        foreach (string separator in new[] { " - ", " — ", " – ", " · " })
        {
            var ending = separator + app;
            if (caption.EndsWith(ending, StringComparison.OrdinalIgnoreCase))
                return caption[..^ending.Length].Trim();
        }
        return caption;
    }

    private static string? HttpUrl(string value) => value.Length <= MaximumUrl
        && Uri.TryCreate(value, UriKind.Absolute, out var url)
        && url.Scheme is "http" or "https" && url.Host.Length != 0 && url.UserInfo.Length == 0
            ? url.AbsoluteUri : null;

    private static bool IsBrowserAddress(AutomationElement.AutomationElementInformation info) =>
        AddressNames.Contains(info.Name) || info.AutomationId is "addressEditBox" or "omnibox" or "urlbar-input";

    private static string? ReadChromiumDocumentAddress(AutomationElement document)
    {
        // Chromium's native RootWebArea exposes the document address, including
        // the scheme the omnibox may visually omit. Never read the Value of a
        // document with an arbitrary author-provided accessibility role or ID.
        var info = document.Current;
        return info.ControlType == ControlType.Document && info.AutomationId == "RootWebArea" && !info.IsPassword
            && document.TryGetCurrentPattern(ValuePattern.Pattern, out var pattern) && pattern is ValuePattern value
            && value.Current.IsReadOnly ? value.Current.Value : null;
    }

    private static bool IsRestrictedAddress(string? address, bool isDocumentAddress)
    {
        if (!Uri.TryCreate(address, UriKind.Absolute, out var url)) return false;
        if (url.Scheme is "http" or "https" or "file") return false;
        return isDocumentAddress || url.Scheme is "about" or "chrome" or "chrome-untrusted" or "chrome-extension"
            or "edge" or "devtools" or "view-source" or "moz-extension" or "javascript" or "data" or "blob";
    }

    private static Focus ReadFocus(nint handle, AutomationElement root)
    {
        if (GetForegroundWindowHandle() != handle) return new(null, false);
        var current = AutomationElement.FocusedElement;
        AutomationElement? document = null;
        bool input = false;
        for (int depth = 0; current != null && depth < 28; depth++)
        {
            var info = current.Current;
            if (info.IsPassword || info.ControlType == ControlType.Edit || info.ControlType == ControlType.ComboBox
                || (depth == 0 && IsInput(current)))
                input = true;
            if (info.ControlType == ControlType.Document)
                document = current;
            var window = TopLevel(info.NativeWindowHandle);
            if (window != 0 && window != handle)
                return new(null, false);
            if (current.Equals(root))
                return new(document, input);
            current = TreeWalker.RawViewWalker.GetParent(current);
        }

        return new(null, false);
    }

    private static VisibleDocument? Visible(AutomationElement element)
    {
        var info = element.Current;
        if (info.IsOffscreen || info.IsPassword || info.BoundingRectangle.IsEmpty) return null;
        var id = element.GetRuntimeId();
        return id.Length == 0 ? null : new(element, string.Join(",", id));
    }

    private static bool IsWholeDocumentEditable(AutomationElement document)
    {
        if (document.Current.IsPassword) return true;
        if (document.TryGetCurrentPattern(ValuePattern.Pattern, out var value) && value is ValuePattern writable
            && !writable.Current.IsReadOnly) return true;
        return document.TryGetCurrentPattern(TextPattern.Pattern, out var pattern) && pattern is TextPattern text
            && text.DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is false;
    }

    private static bool IsInput(AutomationElement node)
    {
        var info = node.Current;
        if (info.IsPassword || info.ControlType == ControlType.Edit || info.ControlType == ControlType.ComboBox
            || info.ControlType == ControlType.Window)
            return true;
        if (info.ControlType == ControlType.Document) return IsWholeDocumentEditable(node);
        if (node.TryGetCurrentPattern(ValuePattern.Pattern, out var valuePattern)
            && valuePattern is ValuePattern value && !value.Current.IsReadOnly) return true;

        // Chromium can expose contenteditable as a Group with only a writable
        // TextPattern, and its descendants can appear as ordinary Text nodes.
        return node.TryGetCurrentPattern(TextPattern.Pattern, out var textPattern)
            && textPattern is TextPattern text
            && text.DocumentRange.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is false;
    }

    private static (bool Selected, string? Text) ReadSelection(AutomationElement document)
    {
        if (!document.TryGetCurrentPattern(TextPattern.Pattern, out var raw) || raw is not TextPattern text
            || text.SupportedTextSelection == SupportedTextSelection.None) return (false, null);

        var selection = new StringBuilder();
        var selected = false;
        foreach (var range in text.GetSelection().Take(8))
        {
            if (range.CompareEndpoints(System.Windows.Automation.Text.TextPatternRangeEndpoint.Start,
                    range, System.Windows.Automation.Text.TextPatternRangeEndpoint.End) == 0) continue;
            selected = true;
            try
            {
                if (!CanReadRange(range)) return (true, null);
                Append(selection, range.GetText(MaximumSelection - selection.Length), MaximumSelection);
            }
            catch (Exception error) when (IsAutomationError(error))
            {
                return (true, null);
            }
            if (selection.Length >= MaximumSelection) break;
        }
        return (selected, selection.Length == 0 ? null : selection.ToString());
    }

    private static bool CanReadRange(System.Windows.Automation.Text.TextPatternRange range)
    {
        if (range.GetAttributeValue(TextPattern.IsReadOnlyAttribute) is not true) return false;
        var children = range.GetChildren();
        if (children.Length > 100) return false;
        var budget = Stopwatch.StartNew();
        foreach (var child in children)
        {
            if (budget.ElapsedMilliseconds >= 120 || IsInput(child)) return false;
            // A range can include a grouping element instead of reporting its nested input directly.
            int examined = 0;
            foreach (var descendant in Descendants(child, 100, budget, 120, _ => true))
            {
                if (++examined >= 100 || IsInput(descendant)) return false;
            }
            if (budget.ElapsedMilliseconds >= 120) return false;
        }
        return true;
    }

    private static string? ReadDocumentText(AutomationElement document)
    {
        var budget = Stopwatch.StartNew();
        var accessible = new StringBuilder();
        string? previous = null;
        foreach (var node in Descendants(document, MaximumTextNodes, budget, 260,
            node => !node.Current.IsOffscreen && !IsDocumentChrome(node.Current.ControlType) && !IsInput(node)))
        {
            var info = node.Current;
            if (info.ControlType != ControlType.Text || info.IsOffscreen || info.IsPassword || IsInput(node)) continue;
            var line = info.Name;
            if (line == previous || string.IsNullOrWhiteSpace(line)) continue;
            Append(accessible, line, MaximumText);
            previous = line;
            if (accessible.Length >= MaximumText) break;
        }
        if (accessible.Length > 0) return accessible.ToString();

        // Some readers expose no static text nodes and surface only readonly visible text ranges.
        if (budget.ElapsedMilliseconds < 260 && document.TryGetCurrentPattern(TextPattern.Pattern, out var raw) && raw is TextPattern text)
        {
            foreach (var range in text.GetVisibleRanges().Take(6))
            {
                if (budget.ElapsedMilliseconds >= 260 || !CanReadRange(range)) continue;
                Append(accessible, range.GetText(MaximumText - accessible.Length), MaximumText);
                if (accessible.Length >= MaximumText) break;
            }
        }

        return accessible.Length == 0 ? null : accessible.ToString();
    }

    private static bool IsDocumentChrome(ControlType type) => type == ControlType.Menu || type == ControlType.MenuBar ||
        type == ControlType.ToolBar || type == ControlType.StatusBar;

    private static void Append(StringBuilder target, string raw, int maximum)
    {
        var text = raw.Replace("\0", "", StringComparison.Ordinal).Replace("\uFFFC", "", StringComparison.Ordinal).Trim();
        var capacity = maximum - target.Length - (target.Length == 0 ? 0 : 1);
        var length = Math.Min(text.Length, capacity);
        if (length <= 0) return;
        if (char.IsHighSurrogate(text[length - 1])) length--;
        if (length <= 0) return;
        if (target.Length != 0) target.Append('\n');
        target.Append(text, 0, length);
    }

    private static IEnumerable<AutomationElement> Descendants(AutomationElement root, int maxNodes,
        Stopwatch timer, int milliseconds, Func<AutomationElement, bool> descend)
    {
        var pending = new Queue<AutomationElement>();
        var walker = TreeWalker.ControlViewWalker;
        pending.Enqueue(root);
        int discovered = 0;
        int delivered = 0;
        while (pending.TryDequeue(out var node) && timer.ElapsedMilliseconds < milliseconds)
        {
            if (node != root)
            {
                yield return node;
                if (++delivered >= maxNodes) yield break;
            }
            if (discovered >= maxNodes || !descend(node)) continue;
            for (var child = walker.GetFirstChild(node); child != null; child = walker.GetNextSibling(child))
            {
                if (timer.ElapsedMilliseconds >= milliseconds || discovered >= maxNodes) break;
                pending.Enqueue(child);
                discovered++;
            }
        }
    }

    private static bool IsAutomationError(Exception error) =>
        error is ElementNotAvailableException or ElementNotEnabledException or COMException or UnauthorizedAccessException
            or InvalidOperationException or ArgumentException or TimeoutException or NotSupportedException;

    private static NativeWindow? ReadNative(nint handle, bool includeMinimized = false)
    {
        if (handle == 0 || !IsWindow(handle) || !IsWindowVisible(handle) || (!includeMinimized && IsIconic(handle)) || GetWindow(handle, 4) != 0)
            return null;
        if ((GetWindowLong(handle, -20) & (0x00000080 | 0x08000000)) != 0) return null;
        if (DwmGetWindowAttribute(handle, 14, out int cloaked, sizeof(int)) == 0 && cloaked != 0) return null;
        if (!GetWindowRect(handle, out var bounds) || bounds.Right <= bounds.Left || bounds.Bottom <= bounds.Top)
            return null;
        var pid = ProcessId(handle);
        if (pid <= 0 || pid == Environment.ProcessId) return null;

        try
        {
            // Check the process and the native frame, not a browser-controlled title.
            using var process = Process.GetProcessById(pid);
            if (!Applications.TryGetValue(process.ProcessName, out var app)) return null;
            var frame = new StringBuilder(120);
            if (GetClassName(handle, frame, frame.Capacity) == 0 || (!(app.Name is "WPS" or "WPS PDF") && !IsSupportedFrame(app.Surface, frame.ToString())))
                return null;

            var caption = new StringBuilder(801);
            if (GetWindowText(handle, caption, caption.Capacity) == 0 || string.IsNullOrWhiteSpace(caption.ToString()))
                return null;
            return new NativeWindow(handle, pid, app, caption.ToString().Trim());
        }
        catch (Exception error) when (error is Win32Exception or ArgumentException or InvalidOperationException)
        {
            return null;
        }
    }

    private static bool IsSupportedFrame(Surface surface, string frame) => surface switch
    {
        Surface.Chromium => frame == "Chrome_WidgetWin_1",
        Surface.Firefox => frame == "MozillaWindowClass",
        Surface.Ai => frame is "Chrome_WidgetWin_1" or "WinUIDesktopWin32WindowClass"
            or "Windows.UI.Core.CoreWindow" or "ApplicationFrameWindow",
        Surface.Local => frame is "OpusApp" or "Chrome_WidgetWin_1" or "Notepad" or "Notepad++",
        Surface.Document => frame is "MozillaWindowClass" or "AcrobatSDIWindow" or "AcrobatMDIWindow" or "SUMATRA_PDF_FRAME",
        _ => false
    };

    private static nint TopLevel(nint window) => window == 0 ? 0 : GetAncestor(window, 2);

    private static int ProcessId(nint window)
    {
        GetWindowThreadProcessId(window, out uint process);
        return unchecked((int)process);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int Left, Top, Right, Bottom;
    }

    [return: MarshalAs(UnmanagedType.Bool)]
    private delegate bool EnumWindowsCallback(nint hWnd, nint extra);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint window, uint flags);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint window, out uint process);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumWindows(EnumWindowsCallback callback, nint extra);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindowVisible(nint window);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint window);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint window, uint relation);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongW")]
    private static extern int GetWindowLong(nint window, int index);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint window, out Rect rect);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint window, StringBuilder name, int maximum);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(nint window, StringBuilder title, int maximum);

    [DllImport("dwmapi.dll")]
    private static extern int DwmGetWindowAttribute(nint window, uint attribute, out int value, int size);
}
