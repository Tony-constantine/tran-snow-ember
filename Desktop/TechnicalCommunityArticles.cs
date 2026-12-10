using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using HtmlAgilityPack;

namespace TranSnowEmber;

internal static class TechnicalCommunityArticles
{
    private enum Site
    {
        Other, WeChat, Zhihu, Csdn, Juejin, CnBlogs, SegmentFault, OsChina, V2ex, Tencent, Aliyun,
        Cto51, InfoQ, GitHub, GitHubDocs, GitLabDocs, StackExchange, Mdn, MicrosoftLearn, Dev, HackerNews, Gitee, Arxiv, Jianshu
    }

    private enum Page
    {
        None, WeChatArticle, ZhihuColumn, ZhihuQuestion, CsdnBlog, CsdnQuestion, CsdnThread, JuejinArticle,
        CnBlogsPost, SegmentFaultArticle, SegmentFaultQuestion, OsChinaArticle, OsChinaQuestion, V2exThread, TencentArticle,
        AliyunArticle, Cto51Blog, InfoQArticle, GitProject, GitMarkdown, GitDiscussion, GitHubDocumentation, GitLabDocumentation,
        StackQuestion, MdnDocumentation, LearnDocumentation, DevArticle, HackerNewsThread, GiteeProject,
        ArxivAbstract, JianshuArticle
    }

    private static readonly HashSet<string> GitNavigation = new(StringComparer.OrdinalIgnoreCase)
    {
        "about", "account", "apps", "auth", "collections", "contact", "customer-stories", "dashboard",
        "enterprise", "events", "explore", "features", "join", "login", "marketplace", "new", "notifications",
        "orgs", "pricing", "readme", "search", "security", "settings", "signup", "site", "solutions", "sponsors",
        "topics", "trending", "users"
    };

    private static readonly Regex LakeContent = new(@"GLOBAL_CONFIG\.larkContent\s*=\s*'((?:\\.|[^'\\])*)'",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex LakeSingleQuote = new(@"\\(?:\\|')", RegexOptions.CultureInvariant);

    internal static bool IsKnownSite(Uri address) => SiteFor(address) != Site.Other;

    internal static bool IsSupportedPage(Uri address) => MatchPage(address) != Page.None;

    internal static IReadOnlyList<HtmlNode> FindBodies(HtmlNode document, Uri address) => MatchPage(address) switch
    {
        Page.WeChatArticle => One(document, "//*[@id='js_content']"),
        Page.ZhihuColumn => One(document, Class("Post-RichTextContainer") + Class("RichText"),
            Class("Post-RichText"), "//*[@itemprop='articleBody']"),
        Page.ZhihuQuestion => ZhihuQuestion(document, address),
        Page.CsdnBlog => One(document, "//*[@id='content_views']", "//*[@id='article_content']"),
        Page.CsdnQuestion => Thread(document, Class("question-content"), Class("answer-content")),
        Page.CsdnThread => One(document, Class("post_body"), "//*[@id='post_content']"),
        Page.JuejinArticle => One(document, "//*[@id='article-root']", Class("article-content") + Class("markdown-body"),
            Class("markdown-body")),
        Page.CnBlogsPost => One(document, "//*[@id='cnblogs_post_body']", "//*[@id='post_detail']"),
        Page.SegmentFaultArticle => One(document, Class("article") + Class("fmt"), Class("article__content"),
            Class("article-content"), "//*[@itemprop='articleBody']"),
        Page.SegmentFaultQuestion => Thread(document, Class("question") + Class("fmt") + " | " +
            Class("question") + HasClass("fmt"), Class("answer") + Class("fmt") + " | " + Class("answer") + HasClass("fmt")),
        Page.OsChinaArticle => One(document, "//*[@id='articleContent']", "//*[@id='blogContent']", Class("article-detail") +
            Class("article-content"), Class("article-content"), Class("content") + Class("editor-view"),
            "//*[@itemprop='articleBody']"),
        Page.OsChinaQuestion => Thread(document, "//*[@id='articleContent']", Class("answers-list") + Class("answer-content")),
        Page.V2exThread => Thread(document, Class("topic_content"), Class("reply_content")),
        Page.TencentArticle => One(document, Class("mod-content__markdown"), Class("com-markdown-collpase"),
            Class("article-content"), Class("mod-article-content"), "//*[@itemprop='articleBody']"),
        Page.AliyunArticle => AliyunArticle(document),
        Page.Cto51Blog => One(document, "//*[@id='result']", "//*[@id='article_content']", Class("article-content"),
            Class("artical-content"), "//*[@itemprop='articleBody']"),
        Page.InfoQArticle => One(document, Class("article-content"), Class("article-detail-content"),
            Class("article-body"), "//*[@itemprop='articleBody']"),
        Page.GitProject => One(document, "//*[@id='readme']//article", Class("repository-content") +
            "/descendant::article" + HasClass("markdown-body")),
        Page.GitMarkdown => One(document, "//article" + HasClass("markdown-body"),
            "//*[@data-testid='markdown-body']"),
        Page.GitDiscussion => Thread(document, "//*[@data-testid='issue-body']//*[@data-testid='markdown-body']",
            "//*[@data-testid='markdown-body'] | " + Class("comment-body") + HasClass("markdown-body"),
            firstInRepliesIsOpening: true),
        Page.GitHubDocumentation => One(document, "//*[@id='article-contents']", "//article" + HasClass("markdown-body")),
        Page.GitLabDocumentation => One(document, "//main" + Class("docs-content")),
        Page.StackQuestion => StackQuestion(document),
        Page.MdnDocumentation => One(document, "//*[@id='content']" + Class("layout__body"),
            "//*[@id='content']//article", "//main//article"),
        Page.LearnDocumentation => One(document, "//*[@id='main']//div" + HasClass("content") + "[p or pre or h2 or section]",
            "//*[@id='main']//article"),
        Page.DevArticle => One(document, "//*[@id='article-body']", Class("crayons-article__body")),
        Page.HackerNewsThread => Thread(document, Class("toptext"), Class("commtext")),
        Page.GiteeProject => GiteeReadme(document),
        Page.ArxivAbstract => One(document, "//blockquote" + HasClass("abstract"), "//*[@id='abs']//blockquote"),
        Page.JianshuArticle => One(document, "//article" + HasClass("_2rhmJa"), "//*[@itemprop='articleBody']", "//article"),
        _ => []
    };

    private static IReadOnlyList<HtmlNode> ZhihuQuestion(HtmlNode document, Uri address)
    {
        var id = Segments(address).ElementAtOrDefault(3);
        var answers = Class("AnswerItem") + Class("RichText") + "[@itemprop='text']";
        var question = Class("QuestionRichText") + Class("RichText");
        if (id is not null)
        {
            var candidates = Class("AnswerItem") + "[@data-zop or @data-za-extra-module]";
            var onlyAnswer = document.SelectNodes(candidates)?.FirstOrDefault(node =>
                HasJsonId(node.GetAttributeValue("data-zop", ""), id) ||
                HasJsonId(node.GetAttributeValue("data-za-extra-module", ""), id));
            if (onlyAnswer is not null)
                return One(onlyAnswer, "." + Class("RichText") + "[@itemprop='text']", "." + Class("RichText"));
            var visibleAnswers = document.SelectNodes(answers);
            if (visibleAnswers?.Count == 1) return [visibleAnswers[0]];
            return One(document, question);
        }
        return Thread(document, question, answers);
    }

    private static bool HasJsonId(string attribute, string id)
    {
        if (attribute.Length is 0 or > 16_000) return false;
        try
        {
            using var data = JsonDocument.Parse(HtmlEntity.DeEntitize(attribute));
            var root = data.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return false;
            if (root.TryGetProperty("card", out var card) && card.ValueKind == JsonValueKind.Object) root = card;
            return (root.TryGetProperty("itemId", out var identifier) || root.TryGetProperty("contentId", out identifier)) &&
                identifier.ToString() == id;
        }
        catch (JsonException) { return false; }
    }

    private static IReadOnlyList<HtmlNode> StackQuestion(HtmlNode document)
    {
        var question = document.SelectSingleNode("//*[@id='question']" + Class("js-post-body"));
        var answers = Class("answer");
        var accepted = document.SelectSingleNode(answers + HasClass("accepted-answer") + Class("js-post-body"));
        var replies = document.SelectNodes(answers + Class("js-post-body"))?.AsEnumerable() ?? [];
        return (new[] { question, accepted }).OfType<HtmlNode>().Concat(replies).Distinct().Take(4).ToArray();
    }

    private static IReadOnlyList<HtmlNode> AliyunArticle(HtmlNode document)
    {
        // The current editor can render a public article from a static Lake HTML string.
        // Only read that string literal; script and page interactions stay outside the reader.
        if (document.SelectSingleNode("//*[@id='lark-content']") is { } viewer)
        {
            if (viewer.ChildNodes.Any(child => child.NodeType == HtmlNodeType.Element)) return [viewer];
            foreach (var script in document.SelectNodes("//script[not(@src)]")?.AsEnumerable() ?? [])
            {
                if (script.InnerText.Length > 1_300_000 || !script.InnerText.Contains("GLOBAL_CONFIG.larkContent", StringComparison.Ordinal))
                    continue;
                var value = LakeContent.Match(script.InnerText);
                if (!value.Success || value.Groups[1].Length > 1_200_000) continue;
                try
                {
                    var literal = LakeSingleQuote.Replace(value.Groups[1].Value, match => match.Value == @"\'" ? "'" : match.Value);
                    var payload = JsonSerializer.Deserialize<string>("\"" + literal + "\"");
                    if (payload is null || !payload.StartsWith("<!doctype lake>", StringComparison.OrdinalIgnoreCase)) continue;
                    var article = new HtmlDocument { OptionMaxNestedChildNodes = 160 };
                    article.LoadHtml("<article>" + payload[15..] + "</article>");
                    foreach (var card in article.DocumentNode.SelectNodes("//card[@name='codeblock']")?.AsEnumerable() ?? [])
                        RestoreCode(card);
                    if (article.DocumentNode.SelectSingleNode("//article") is { } body) return [body];
                }
                catch (Exception error) when (error is JsonException or ArgumentException or InvalidOperationException)
                {
                    // Layout changes may remove the public static body. Keep the foreground fallback available.
                }
            }
            return [];
        }
        return One(document, "//*[@id='article-content']", Class("article-body"), "//*[@itemprop='articleBody']");
    }

    private static void RestoreCode(HtmlNode card)
    {
        var value = card.GetAttributeValue("value", "");
        if (value.Length > 160_000 || !value.StartsWith("data:", StringComparison.Ordinal)) return;
        try
        {
            using var data = JsonDocument.Parse(Uri.UnescapeDataString(HtmlEntity.DeEntitize(value[5..])));
            if (data.RootElement.ValueKind == JsonValueKind.Object && data.RootElement.TryGetProperty("code", out var code) &&
                code.ValueKind == JsonValueKind.String && code.GetString() is { Length: > 0 and <= 20_000 } text)
                card.ParentNode?.ReplaceChild(HtmlNode.CreateNode("<pre><code>" + WebUtility.HtmlEncode(text) + "</code></pre>"), card);
        }
        catch (JsonException) { }
    }

    private static IReadOnlyList<HtmlNode> GiteeReadme(HtmlNode document)
    {
        if (document.SelectSingleNode("//*[@id='git-readme']//blob-markdown-renderer//textarea" + HasClass("content"))
            is { } authorMarkdown)
        {
            var markdown = HtmlEntity.DeEntitize(authorMarkdown.InnerText);
            if (markdown.Length is > 0 and <= 500_000)
                return [HtmlNode.CreateNode("<pre>" + WebUtility.HtmlEncode(markdown) + "</pre>")];
        }
        return One(document, "//*[@id='git-readme']" + Class("markdown-body"), "//*[@id='readme']//article",
            "//*[@id='readme']" + HasClass("markdown-body"), "//*[@id='readme']" + Class("markdown-body"), "//*[@id='readme_content']");
    }

    private static IReadOnlyList<HtmlNode> One(HtmlNode document, params string[] selectors)
    {
        foreach (var selector in selectors)
            if (document.SelectSingleNode(selector) is { } body)
                return [body];
        return [];
    }

    private static IReadOnlyList<HtmlNode> Thread(HtmlNode document, string opening, string replies,
        bool firstInRepliesIsOpening = false)
    {
        var first = document.SelectSingleNode(opening);
        var more = document.SelectNodes(replies)?.AsEnumerable() ?? [];
        if (firstInRepliesIsOpening && first is not null)
            more = more.Where(reply => !reply.Ancestors().Contains(first) && !first.Ancestors().Contains(reply));
        return (new[] { first }).OfType<HtmlNode>().Concat(more).Distinct().Take(4).ToArray();
    }

    private static string Class(string token) => "//*" + HasClass(token);

    private static string HasClass(string token) =>
        $"[contains(concat(' ', normalize-space(@class), ' '), ' {token} ')]";

    private static Page MatchPage(Uri address)
    {
        if (address.Scheme is not ("http" or "https")) return Page.None;
        var host = address.IdnHost.TrimEnd('.');
        var parts = Segments(address);
        string Part(int position) => position < parts.Length ? parts[position] : "";
        bool Number(int position) => Part(position) is { Length: > 0 and <= 24 } value && value.All(char.IsAsciiDigit);
        bool Slug(int position) => Part(position) is { Length: > 0 and <= 160 } value &&
            value.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.');
        return SiteFor(address) switch
        {
            Site.WeChat when Part(0) == "s" && (parts.Length == 1 && HasQueryKey(address, "mid") || parts.Length == 2 && Slug(1)) => Page.WeChatArticle,
            Site.Zhihu when host == "zhuanlan.zhihu.com" && Part(0) == "p" && Number(1) => Page.ZhihuColumn,
            Site.Zhihu when host is "www.zhihu.com" or "zhihu.com" && Part(0) == "question" && Number(1) &&
                (parts.Length == 2 || parts.Length == 4 && Part(2) == "answer" && Number(3)) => Page.ZhihuQuestion,
            Site.Csdn when host == "blog.csdn.net" && Part(1) == "article" && Part(2) == "details" && Number(3) => Page.CsdnBlog,
            Site.Csdn when host == "ask.csdn.net" && Part(0) == "questions" && Number(1) => Page.CsdnQuestion,
            Site.Csdn when host == "bbs.csdn.net" && Part(0) == "topics" && Number(1) => Page.CsdnThread,
            Site.Juejin when Part(0) == "post" && Number(1) => Page.JuejinArticle,
            Site.CnBlogs when parts.Length == 3 && Slug(0) && Part(1) is "p" or "articles" &&
                (Number(2) || Slug(2) && Part(2).EndsWith(".html", StringComparison.OrdinalIgnoreCase)) => Page.CnBlogsPost,
            Site.SegmentFault when Part(0) == "a" && Number(1) => Page.SegmentFaultArticle,
            Site.SegmentFault when Part(0) == "q" && Number(1) => Page.SegmentFaultQuestion,
            Site.OsChina when host == "my.oschina.net" && (Part(1) == "blog" && Number(2) ||
                Part(0) == "u" && Number(1) && Part(2) == "blog" && Number(3)) ||
                host is "oschina.net" or "www.oschina.net" && Part(0) == "news" && Number(1) => Page.OsChinaArticle,
            Site.OsChina when host is "oschina.net" or "www.oschina.net" && Part(0) == "question" && parts.Length == 2 &&
                Part(1).Split('_') is [var user, var question] && user.Length > 0 && question.Length > 0 &&
                user.All(char.IsAsciiDigit) && question.All(char.IsAsciiDigit) => Page.OsChinaQuestion,
            Site.V2ex when Part(0) == "t" && Number(1) => Page.V2exThread,
            Site.Tencent when host == "cloud.tencent.com" && Part(0) == "developer" && Part(1) == "article" && Number(2) ||
                host == "developer.cloud.tencent.com" && Part(0) == "article" && Number(1) => Page.TencentArticle,
            Site.Aliyun when host == "developer.aliyun.com" && Part(0) == "article" && Number(1) => Page.AliyunArticle,
            Site.Cto51 when host == "blog.51cto.com" && Slug(0) && Number(1) => Page.Cto51Blog,
            Site.InfoQ when Part(0) == "article" && Slug(1) => Page.InfoQArticle,
            Site.GitHub when Slug(0) && !GitNavigation.Contains(Part(0)) && Slug(1) => parts.Length switch
            {
                2 => Page.GitProject,
                >= 5 when Part(2) == "blob" && IsGitDocument(parts[^1]) => Page.GitMarkdown,
                4 when Part(2) is "issues" or "pull" or "discussions" && Number(3) => Page.GitDiscussion,
                _ => Page.None
            },
            Site.GitHubDocs when parts.Length >= 3 && Part(1) != "search" => Page.GitHubDocumentation,
            Site.GitLabDocs when parts.Length >= 2 && Part(0) is "user" or "administration" or "api" or "ci" or
                "development" or "install" or "integration" or "runner" or "security" or "subscriptions" => Page.GitLabDocumentation,
            Site.StackExchange when Part(0) == "questions" && Number(1) => Page.StackQuestion,
            Site.Mdn when Part(1) == "docs" && parts.Length >= 4 => Page.MdnDocumentation,
            Site.MicrosoftLearn when Part(0).Contains('-') && parts.Length >= 4 &&
                Part(1) is not ("search" or "training" or "answers" or "credentials") => Page.LearnDocumentation,
            Site.Dev when parts.Length == 2 && Slug(0) && Slug(1) && Part(1).Contains('-') &&
                Part(0) is not ("t" or "tags" or "search" or "videos" or "pod" or "dashboard") => Page.DevArticle,
            Site.HackerNews when Part(0) == "item" && parts.Length == 1 && HasQueryKey(address, "id") => Page.HackerNewsThread,
            Site.Gitee when parts.Length == 2 && Slug(0) && !GitNavigation.Contains(Part(0)) && Slug(1) => Page.GiteeProject,
            Site.Arxiv when Part(0) == "abs" && parts.Length >= 2 && char.IsAsciiDigit(parts[^1][0]) &&
                parts[^1].Length <= 32 => Page.ArxivAbstract,
            Site.Jianshu when Part(0) == "p" && Slug(1) => Page.JianshuArticle,
            _ => Page.None
        };
    }

    private static bool IsGitDocument(string file) => System.IO.Path.GetExtension(file).ToLowerInvariant() is
        ".md" or ".markdown" or ".rst" or ".adoc" or ".asciidoc";

    private static bool HasQueryKey(Uri address, string key) => address.Query.TrimStart('?').Split('&')
        .Any(parameter => parameter.StartsWith(key + "=", StringComparison.Ordinal) &&
            parameter.AsSpan(key.Length + 1).Length is > 0 and <= 24 &&
            parameter[(key.Length + 1)..].All(char.IsAsciiDigit));

    private static string[] Segments(Uri address) => address.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);

    private static Site SiteFor(Uri address)
    {
        var host = address.IdnHost.TrimEnd('.');
        if (host == "mp.weixin.qq.com") return Site.WeChat;
        if (On("zhihu.com")) return Site.Zhihu;
        if (On("csdn.net")) return Site.Csdn;
        if (On("juejin.cn")) return Site.Juejin;
        if (On("cnblogs.com")) return Site.CnBlogs;
        if (On("segmentfault.com")) return Site.SegmentFault;
        if (On("oschina.net")) return Site.OsChina;
        if (On("v2ex.com")) return Site.V2ex;
        if (On("cloud.tencent.com")) return Site.Tencent;
        if (host == "developer.aliyun.com") return Site.Aliyun;
        if (On("51cto.com")) return Site.Cto51;
        if (On("infoq.cn") || On("infoq.com")) return Site.InfoQ;
        if (host == "docs.github.com") return Site.GitHubDocs;
        if (host is "github.com" or "www.github.com") return Site.GitHub;
        if (host == "docs.gitlab.com") return Site.GitLabDocs;
        if (On("stackoverflow.com") || On("stackexchange.com") ||
            host is "superuser.com" or "serverfault.com" or "askubuntu.com") return Site.StackExchange;
        if (host == "developer.mozilla.org") return Site.Mdn;
        if (host == "learn.microsoft.com") return Site.MicrosoftLearn;
        if (host is "dev.to" or "www.dev.to") return Site.Dev;
        if (host == "news.ycombinator.com") return Site.HackerNews;
        if (host is "gitee.com" or "www.gitee.com") return Site.Gitee;
        if (host is "arxiv.org" or "www.arxiv.org") return Site.Arxiv;
        if (On("jianshu.com")) return Site.Jianshu;
        return Site.Other;

        bool On(string domain) => host == domain || host.EndsWith("." + domain, StringComparison.Ordinal);
    }
}
