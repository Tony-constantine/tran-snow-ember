using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Threading;
using Microsoft.Win32;

namespace TranSnowEmber;

internal sealed class DesktopCaptureSession : IDisposable
{
    private readonly LibraryStore store;
    private readonly MainWindow library;
    private readonly OrbWindow orb;
    private readonly CaptureCardWindow card;
    private readonly DispatcherTimer observer = new() { Interval = TimeSpan.FromMilliseconds(650) };
    private readonly CancellationTokenSource stop = new();
    private readonly OllamaSummaryClient ollama = new();
    private readonly PublicArticleReader articles = new();
    private bool disposed, observing, capturing, manual, working, runRequested;
    private string? foldedId, shownId, observedUrl;
    private StudyRecord? displayed;
    private ForegroundTarget? recentUnkeyedTarget;
    private string? recentUnkeyedRecord;
    private string? nextTopic, matchedTopic;
    private string[] knownTopics = [];

    public DesktopCaptureSession(LibraryStore store, MainWindow library, OrbWindow orb,
        CaptureCardWindow card, Action showLibrary)
    {
        this.store = store;
        this.library = library;
        this.orb = orb;
        this.card = card;
        observer.Tick += async (_, _) => await ObserveActiveWindow();
        orb.CaptureRequested += RequestCapture;
        orb.ManualCaptureRequested += RequestManual;
        orb.TopicRequested += RequestFloatingTopic;
        orb.AutomaticTopicRequested += ClearNextTopic;
        library.ZoteroRequested += RequestZotero;
        orb.ZoteroRequested += RequestZotero;
        library.PasteRequested += RequestManual;
        orb.LibraryRequested += showLibrary;
        card.OrbRequested += Fold;
        card.LibraryRequested += showLibrary;
        card.RecordRequested += record =>
        {
            showLibrary();
            library.RevealRecord(record);
        };
        card.ManualCaptureRequested += async (url, title, original) => await SaveManual(url, title, original);
        card.RetrySummaryRequested += async record => await RetrySummary(record);
        library.CaptureSummaryRequested += RequestRetrySummary;
        library.CaptureTopicRequested += RequestTopic;
        library.TopicImportRequested += ImportTopic;
        library.FetchCapturedTextRequested += EnrichRecord;
        card.AssignTopicRequested += AssignTopic;
        store.Records.CollectionChanged += OnRecordsChanged;
        store.TopicChanged += OnTopicChanged;
        RefreshKnownTopics();
        ShowTopic();
    }

    public void Start(bool integration)
    {
        ShowOrb();
        if (integration)
        {
            observer.Start();
            RequestSummaryWork();
        }
    }

    public void ShowOrb()
    {
        if (disposed) return;
        card.Hide();
        if (!orb.IsVisible) orb.Show();
    }

    public void RequestCapture() => RequestSource(false);
    private void RequestZotero() => RequestSource(true);
    private async void RequestSource(bool zotero)
    {
        if (disposed || capturing) return;
        if (manual)
        {
            card.Activate();
            return;
        }
        if (!library.IsEnabled)
        {
            library.OwnedWindows.Cast<Window>().FirstOrDefault(window => window.IsVisible)?.Activate();
            return;
        }

        var foreground = ForegroundCapture.GetForegroundWindowHandle();
        var preferred = zotero || ForegroundCapture.IsOwnWindow(foreground) ? 0 : foreground;
        capturing = true;
        try
        {
            orb.SetState(CaptureOrbState.Saving, "正在识别来源");
            var source = await Task.Run(() => zotero ? ForegroundCapture.ZoteroPapers() : ForegroundCapture.ForCapture(preferred));
            if (disposed) return;
            ForegroundTarget? target = source.ActiveTarget;
            if (preferred != 0 && source.ForegroundWindow != preferred && target?.Handle != preferred)
            {
                OpenManual(message: "发起收录时的窗口已改变。请重新选择来源，或在这里粘贴内容。");
                return;
            }
            if (target is null && source.Candidates.Count == 1 && !source.Candidates[0].RequiresConfirmation) target = source.Candidates[0];
            if (target is null && source.Candidates.Count > 0)
            {
                orb.SetState(CaptureOrbState.Ambiguous, "请选择收录来源");
                target = new CaptureTargetWindow(library, source.Candidates).Choose();
                if (target is null) { orb.SetState(CaptureOrbState.Unidentified); return; }
            }
            if (target is null)
            {
                SetMatchedTopic(null);
                OpenManual(message: zotero ? "未找到 Zotero 论文，请在阅读器打开 PDF 后重试。" : "没有识别到明确的资料，可以粘贴正文、选段或网址。");
                return;
            }
            if (target.Kind == "note" && target.RequiresConfirmation && target.FilePath == null)
            {
                var path = LocalDocuments.Pick(null,false).FirstOrDefault();
                if (path == null) { orb.SetState(CaptureOrbState.Unsaved); return; }
                target = target with { FilePath=path, DocumentIdentity="local:"+path, Title=Path.GetFileNameWithoutExtension(path) };
            }
            if (target.AmbiguousContent)
            {
                SetMatchedTopic(null);
                ShowOrb();
                orb.SetState(CaptureOrbState.Ambiguous, "请先点击要收录的文章或对话");
                return;
            }

            var content = await Task.Run(() => ForegroundCapture.Extract(target));
            if (disposed) return;
            SetMatchedTopic(MatchTopic(target.Title, target.Url, content.Text));
            if (content.Scope == "unavailable")
            {
                OpenManual(content.Target.Url, content.Target.Title, content.Status ?? "当前资料无法读取，可以粘贴内容。");
                return;
            }
            var parsed = SourceFrom(content.Target, content);
            if (IsWechatAddressOutsideArticle(parsed.Url))
            {
                OpenManual(message: "当前地址是微信公众平台页面。请打开公开文章页，或粘贴实际要收录的原文。");
                return;
            }
            var collected = await ReadPageText(parsed);
            if (disposed) return;
            if (ResolveTopic(collected) is not { } topic)
            {
                orb.SetState(CaptureOrbState.Unsaved);
                return;
            }
            var result = await Capture(collected, topic);
            if (disposed) return;
            CompleteTopic(collected);
            if (content.Target.Url is null && content.Target.DocumentIdentity is null && content.Target.ActiveDocumentToken is not null)
            {
                recentUnkeyedTarget = content.Target;
                recentUnkeyedRecord = result.Record.Id;
            }
            observedUrl = content.Target.Url ?? content.Target.DocumentIdentity ?? recentUnkeyedRecord;
            foldedId = null;
            ShowSaved(result.Record);
        }
        catch (Exception error) when (IsCaptureError(error))
        {
            if (!disposed)
            {
                ShowOrb();
                orb.SetState(CaptureOrbState.Error, error.Message);
            }
        }
        finally { capturing = false; }
    }

    private async Task ObserveActiveWindow()
    {
        if (disposed || observing || capturing || manual || card.IsActive ||
            !library.IsEnabled) return;
        var foreground = ForegroundCapture.GetForegroundWindowHandle();
        // A click in snowember UI should not replace the card with a background candidate.
        if (foreground == 0 || ForegroundCapture.IsOwnWindow(foreground)) return;
        observing = true;
        try
        {
            var observation = await Task.Run(() => ForegroundCapture.Observe(foreground));
            if (disposed || capturing || manual || card.IsActive || !library.IsEnabled ||
                ForegroundCapture.GetForegroundWindowHandle() != foreground) return;

            var target = observation.ActiveTarget;
            if (target is null || target.AmbiguousContent || target.RestrictedDocument ||
                (target.Url is null && target.DocumentIdentity is null && target.ActiveDocumentToken is null))
            {
                SetMatchedTopic(null);
                observedUrl = shownId = foldedId = null;
                displayed = null;
                ShowOrb();
                orb.SetState(observation.IsAmbiguous || target?.AmbiguousContent == true
                    ? CaptureOrbState.Ambiguous : CaptureOrbState.Unidentified);
                return;
            }

            SetMatchedTopic(MatchTopic(target.Title, target.Url));
            var identity = target.Url ?? target.DocumentIdentity;
            StudyRecord? saved = null;
            if (target.FilePath != null)
                saved = store.Records.FirstOrDefault(r => r.LocalFiles.Contains(target.FilePath,StringComparer.OrdinalIgnoreCase));
            else if (identity is not null) saved = store.FindCaptureSource(SourceFrom(target));
            else if (recentUnkeyedTarget is { } recent && target.Handle == recent.Handle &&
                target.ProcessId == recent.ProcessId && target.WindowCaption == recent.WindowCaption &&
                target.ActiveDocumentToken == recent.ActiveDocumentToken)
            {
                saved = store.Records.FirstOrDefault(record => record.Id == recentUnkeyedRecord);
                identity = saved?.Id;
            }
            if (!string.Equals(observedUrl, identity, StringComparison.Ordinal))
                foldedId = null;
            observedUrl = identity;
            if (saved is not null && foldedId != saved.Id)
            {
                ShowSaved(saved);
                return;
            }

            shownId = null;
            displayed = null;
            ShowOrb();
            orb.SetState(saved is null ? CaptureOrbState.Unsaved : CaptureOrbState.Saved);
        }
        catch (Exception error) when (IsCaptureError(error))
        {
            if (!disposed && !capturing && !manual && !card.IsActive)
            {
                SetMatchedTopic(null);
                ShowOrb();
                orb.SetState(CaptureOrbState.Unidentified);
            }
        }
        finally { observing = false; }
    }

    private static CaptureSource SourceFrom(ForegroundTarget target, ForegroundContent? content = null) =>
        new(target.Title, target.Url ?? "", Uri.TryCreate(target.Url, UriKind.Absolute, out var address) ? address.Host : target.Application,
            target.Kind, content?.Scope switch
            {
                "selection" => CaptureScope.Selection,
                "accessible" => CaptureScope.AccessibleText,
                _ => CaptureScope.LinkOnly
            }, content?.Text ?? "", target.DocumentIdentity ?? "");

    private async Task<CaptureSaveResult> Capture(CaptureSource source, string topic)
    {
        if (source.DocumentIdentity.StartsWith("local:",StringComparison.Ordinal) &&
            store.Records.FirstOrDefault(r=>r.LocalFiles.Contains(source.DocumentIdentity[6..], StringComparer.OrdinalIgnoreCase)) is { } prior)
        {
            if (!prior.Tags.Contains(topic,StringComparer.OrdinalIgnoreCase))
            {
                var copy=MainWindow.Copy(prior);
                copy.Tags.Add(topic);
                store.Save(copy);
            }
            return new(store.Records.First(r=>r.Id==prior.Id),false);
        }
        var result = await Task.Run(() => store.SaveCapture(source,
            summarize: !string.IsNullOrWhiteSpace(store.GetSetting(OllamaSummaryClient.ModelSetting)), tags: [topic]));
        RequestSummaryWork();
        return result;
    }

    private async Task<CaptureSource> ReadPageText(CaptureSource source)
    {
        if (source.Url.Length==0) return source;
        var hasAccessibleText = source.Scope == CaptureScope.AccessibleText;
        if (source.Scope == CaptureScope.Selection ||
            (hasAccessibleText ? !PublicArticleReader.HasSiteArticleAdaptation(source.Url) : !PublicArticleReader.IsEligible(source.Url)))
            return source;
        orb.SetState(CaptureOrbState.Saving, "正在读取公开正文");
        var article = await articles.Read(source.Url, stop.Token, hasAccessibleText ? TimeSpan.FromSeconds(3) : null);
        return article is null ? source : source with
        {
            Title = string.IsNullOrWhiteSpace(article.Title) ? source.Title : article.Title,
            Scope = CaptureScope.AccessibleText,
            OriginalText = article.Text
        };
    }

    private static bool IsWechatAddressOutsideArticle(string url) =>
        Uri.TryCreate(url, UriKind.Absolute, out var address) && address.IdnHost.Equals("mp.weixin.qq.com", StringComparison.OrdinalIgnoreCase) &&
        address.AbsolutePath != "/s" && !address.AbsolutePath.StartsWith("/s/", StringComparison.Ordinal);

    private Window ActiveOwner => Application.Current.Windows.Cast<Window>().FirstOrDefault(window => window.IsActive)
        ?? (card.IsVisible ? (Window)card : library);

    private string? MatchTopic(string? title, string? url, string? originalText = null)
    {
        return CaptureTopicMatcher.Match(title, url, knownTopics, originalText);
    }

    private string? ResolveTopic(CaptureSource source)
    {
        var match = MatchTopic(source.Title, source.Url, source.OriginalText);
        SetMatchedTopic(match);
        return nextTopic ?? match ?? ChooseTopic(source.Title);
    }

    private string? ChooseTopic(string? sourceTitle = null, string? suggestedTopic = null)
    {
        var owner = ActiveOwner;
        var picker = new CaptureTopicWindow(owner.IsVisible && owner.WindowState != WindowState.Minimized ? owner : null,
            knownTopics, suggestedTopic, sourceTitle);
        return picker.ShowDialog() == true ? CanonicalTopic(picker.Topic) : null;
    }

    private void RefreshKnownTopics() => knownTopics = store.ReadTopicNames()
        .Order(StringComparer.CurrentCultureIgnoreCase).ToArray();

    private void OnTopicChanged(string? previous, string? name)
    {
        if (disposed) return;
        RefreshKnownTopics();
        if (previous is null) return;
        if (string.Equals(nextTopic, previous, StringComparison.OrdinalIgnoreCase)) nextTopic = name;
        if (string.Equals(matchedTopic, previous, StringComparison.OrdinalIgnoreCase)) matchedTopic = name;
        ShowTopic();
    }

    private void SetNextTopic(string name)
    {
        if (!CaptureTopicWindow.TryTopic(name, out var topic))
            throw new ArgumentException("请输入有效的知识点名称。", nameof(name));
        nextTopic = CanonicalTopic(topic);
        ShowTopic();
    }

    private string CanonicalTopic(string topic)
    {
        var key = EmberSqlite.TagKey(topic);
        return knownTopics.FirstOrDefault(tag => EmberSqlite.TagKey(tag) == key) ?? topic;
    }

    private void SetMatchedTopic(string? topic)
    {
        if (matchedTopic == topic) return;
        matchedTopic = topic;
        ShowTopic();
    }

    private void CompleteTopic(CaptureSource source)
    {
        nextTopic = null;
        matchedTopic = MatchTopic(source.Title, source.Url, source.OriginalText);
        ShowTopic();
    }

    private void ClearNextTopic()
    {
        if (capturing || disposed) return;
        nextTopic = null;
        ShowTopic();
    }

    private void ShowTopic()
    {
        var topic = nextTopic ?? matchedTopic;
        library.SetActiveCaptureTopic(topic, nextTopic is not null);
        orb.SetCaptureTopic(topic, nextTopic is not null);
        card.SetCaptureTopic(topic);
    }

    private void RequestTopic(string? name)
    {
        if (disposed || capturing) return;
        try
        {
            name ??= ChooseTopic(suggestedTopic: nextTopic ?? matchedTopic ?? library.ViewedTopic);
            if (name is not null) SetNextTopic(name);
        }
        catch (Exception error) when (IsCaptureError(error))
        {
            MessageBox.Show(ActiveOwner, error.Message, "无法设置收录知识点");
        }
    }

    private void RequestFloatingTopic() => RequestTopic(null);

    private async void AssignTopic(StudyRecord record)
    {
        if (disposed || capturing) return;
        capturing = true;
        try
        {
            var source = record.Capture ?? new CaptureSource(record.Title, record.Url, record.Source,
                record.Kind, CaptureScope.LinkOnly, "");
            if (ChooseTopic(source.Title, MatchTopic(source.Title, source.Url, source.OriginalText)) is not { } topic)
                return;
            var updated = await Task.Run(() => store.AssignCaptureTopic(record.Id, topic));
            if (!disposed)
                ShowSaved(updated);
        }
        catch (Exception error) when (IsCaptureError(error))
        {
            if (!disposed) MessageBox.Show(ActiveOwner, error.Message, "无法归入知识点");
        }
        finally { capturing = false; }
    }

    private async void ImportTopic()
    {
        if (disposed || capturing) return;
        var picker = new OpenFileDialog { Title = "选择知识点 TXT", Filter = "纯文本 (*.txt)|*.txt" };
        if (picker.ShowDialog(library) != true) return;
        capturing = true;
        try
        {
            var document = await Task.Run(() => TopicTextImport.Read(picker.FileName));
            if (disposed) return;
            var preview = new TopicTextPreviewWindow(library, document);
            if (preview.ShowDialog() != true) return;
            var result = await Task.Run(() => store.ImportTopicLinks(preview.Topic, document.Links));
            if (disposed) return;
            library.ShowKnowledgePoint(preview.Topic);
            MessageBox.Show(library,
                $"新增 {result.Added} 条，归入已有资料 {result.Attached} 条，原已归入 {result.Existing} 条。",
                "导入知识点完成", MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception error) when (IsCaptureError(error))
        {
            if (!disposed) MessageBox.Show(library, error.Message, "导入失败");
        }
        finally { capturing = false; }
    }

    private async void EnrichRecord(StudyRecord record)
    {
        if (disposed || capturing) return;
        var owner = ActiveOwner;
        var url = record.Capture?.Url ?? record.Url;
        if (!PublicArticleReader.IsEligible(url))
        {
            MessageBox.Show(owner, "此地址无法直接读取公开正文。可打开目标资料，从前台收录选段或手动粘贴。", "补读正文");
            return;
        }
        capturing = true;
        try
        {
            orb.ShowStatus("正在补读正文");
            var original = new CaptureSource(record.Title, url, record.Source, record.Kind, CaptureScope.LinkOnly, "");
            var enriched = await ReadPageText(original);
            if (disposed) return;
            if (enriched.Scope == CaptureScope.LinkOnly)
            {
                MessageBox.Show(owner, "没有取得可用的公开正文。原记录已保留，可以打开文章后收录选段或粘贴原文。", "补读正文");
                return;
            }
            var updated = await Task.Run(() => store.EnrichCapturedText(record.Id, enriched,
                summarize: !string.IsNullOrWhiteSpace(store.GetSetting(OllamaSummaryClient.ModelSetting))));
            if (disposed) return;
            library.RevealRecord(updated);
            RequestSummaryWork();
        }
        catch (Exception error) when (IsCaptureError(error))
        {
            if (!disposed) MessageBox.Show(owner, error.Message, "无法补读正文");
        }
        finally
        {
            capturing = false;
            if (!disposed) orb.SetState(CaptureOrbState.Ready);
        }
    }

    private void OpenManual(string? url = null, string? title = null, string? message = null)
    {
        if (disposed) return;
        manual = true;
        shownId = null;
        displayed = null;
        card.ShowManualCapture(url, title, message);
        orb.Hide();
        if (!card.IsVisible) card.Show();
        card.Activate();
    }

    private void RequestManual()
    {
        if (capturing) return;
        if (manual) { card.Activate(); return; }
        OpenManual();
    }

    private async Task SaveManual(string url, string? title, string? original)
    {
        if (disposed || capturing) return;
        url = url.Trim();
        original = original?.Trim() ?? "";
        Uri? address = null;
        if (url.Length > 0 && (!Uri.TryCreate(url, UriKind.Absolute, out address) ||
            address.Scheme is not ("http" or "https") || address.Host.Length == 0))
        {
            card.ShowManualCaptureError("请输入完整的 HTTP 或 HTTPS 网址。");
            return;
        }
        if (url.Length == 0 && original.Length == 0)
        {
            card.ShowManualCaptureError("粘贴一段文字或一个网址即可收录。");
            return;
        }
        title = title?.Trim();
        title = string.IsNullOrWhiteSpace(title)
            ? address?.Host ?? original[..Math.Min(70, original.Length)].Split('\n')[0].Trim()
            : title;
        capturing = true;
        card.SetManualCapturePending(true);
        try
        {
            var input = new CaptureSource(title, url, address?.Host ?? "手动粘贴",
                address is null ? "note" : "web", original.Length == 0 ? CaptureScope.LinkOnly : CaptureScope.Selection, original);
            var collected = await ReadPageText(input);
            if (disposed) return;
            if (ResolveTopic(collected) is not { } topic) return;
            var result = await Capture(collected, topic);
            if (!disposed)
            {
                CompleteTopic(collected);
                manual = false;
                ShowSaved(result.Record);
            }
        }
        catch (Exception error) when (IsCaptureError(error))
        {
            if (!disposed) card.ShowManualCaptureError(error.Message);
        }
        finally
        {
            capturing = false;
            if (!disposed) card.SetManualCapturePending(false);
        }
    }

    private void ShowSaved(StudyRecord record)
    {
        if (shownId == record.Id && card.IsVisible && displayed is { } previous &&
            previous.SummaryState == record.SummaryState && previous.Revision == record.Revision &&
            previous.GeneratedSummary == record.GeneratedSummary) return;
        shownId = record.Id;
        displayed = record;
        orb.SetState(CaptureOrbState.Saved);
        orb.Hide();
        card.ShowSavedRecord(record);
        if (!card.IsVisible) card.Show();
    }

    public void Fold()
    {
        if (capturing) return;
        manual = false;
        foldedId = shownId;
        shownId = null;
        displayed = null;
        ShowOrb();
    }

    private void OnRecordsChanged(object? sender, System.Collections.Specialized.NotifyCollectionChangedEventArgs e)
    {
        if (disposed) return;
        RefreshKnownTopics();
        if (manual || shownId is not { } id) return;
        var record = store.Records.FirstOrDefault(row => row.Id == id);
        if (record is not null) ShowSaved(record);
        else
        {
            shownId = foldedId = null;
            displayed = null;
            ShowOrb();
            orb.SetState(CaptureOrbState.Unidentified);
        }
    }

    private async Task RetrySummary(StudyRecord record)
    {
        var owner = ActiveOwner;
        try
        {
            if (string.IsNullOrWhiteSpace(store.GetSetting(OllamaSummaryClient.ModelSetting)))
            {
                MessageBox.Show(owner, "请先在记录库的「数据与设置」里选择本机模型。", "雪烬");
                return;
            }
            await Task.Run(() => store.QueueCaptureSummary(record.Id));
            RequestSummaryWork();
        }
        catch (Exception error) when (IsCaptureError(error))
        {
            if (!disposed) MessageBox.Show(owner, error.Message, "无法生成摘要");
        }
    }

    private async void RequestRetrySummary(StudyRecord record) => await RetrySummary(record);

    public void RequestSummaryWork()
    {
        if (disposed) return;
        runRequested = true;
        if (!working) _ = ProcessSummaries();
    }

    private async Task ProcessSummaries()
    {
        working = true;
        var token = stop.Token;
        try
        {
            do
            {
                runRequested = false;
                while (!token.IsCancellationRequested)
                {
                    var model = await Task.Run(() => store.GetSetting(OllamaSummaryClient.ModelSetting), token);
                    if (string.IsNullOrWhiteSpace(model)) break;
                    var job = await Task.Run(() => store.TryStartNextCaptureSummary(), token);
                    if (job is null) break;
                    if (string.IsNullOrWhiteSpace(job.OriginalText))
                    {
                        await Task.Run(() => store.CompleteCaptureSummary(job, null, "没有可整理的正文。"), token);
                        continue;
                    }
                    try
                    {
                        var summary = await ollama.Generate(model, job.Title, job.OriginalText, token, job.Topic);
                        await Task.Run(() => store.CompleteCaptureSummary(job, summary.Summary,
                            suggestedTags: summary.SuggestedTags), token);
                    }
                    catch (OperationCanceledException) when (token.IsCancellationRequested)
                    {
                        if (!disposed) store.ReleaseCaptureSummary(job);
                        break;
                    }
                    catch (Exception error) when (error is HttpRequestException or IOException or JsonException or OperationCanceledException)
                    {
                        var reason = error is OperationCanceledException ? "本机 Ollama 生成超时。" :
                            error is HttpRequestException ? "无法生成，请检查本机 Ollama 和所选模型。" : "模型返回的摘要无法读取。";
                        if (!disposed) await Task.Run(() => store.CompleteCaptureSummary(job, null, reason));
                        if (error is HttpRequestException or OperationCanceledException) break;
                    }
                }
            } while (runRequested && !token.IsCancellationRequested);
        }
        catch (Exception error) when (IsCaptureError(error) || error is OperationCanceledException)
        {
            if (!disposed && error is not OperationCanceledException && orb.IsVisible)
                orb.ShowStatus("本机摘要暂未处理");
        }
        finally
        {
            working = false;
        }
    }

    private static bool IsCaptureError(Exception error) => error is IOException or UnauthorizedAccessException
        or InvalidOperationException or ArgumentException or COMException or OperationCanceledException;

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        observer.Stop();
        stop.Cancel();
        stop.Dispose();
        store.Records.CollectionChanged -= OnRecordsChanged;
        store.TopicChanged -= OnTopicChanged;
        library.CaptureSummaryRequested -= RequestRetrySummary;
        library.ZoteroRequested -= RequestZotero;
        orb.ZoteroRequested -= RequestZotero;
        library.PasteRequested -= RequestManual;
        library.CaptureTopicRequested -= RequestTopic;
        library.TopicImportRequested -= ImportTopic;
        library.FetchCapturedTextRequested -= EnrichRecord;
        card.AssignTopicRequested -= AssignTopic;
        orb.TopicRequested -= RequestFloatingTopic;
        orb.AutomaticTopicRequested -= ClearNextTopic;
    }
}
