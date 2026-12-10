using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text;
using HtmlAgilityPack;

namespace TranSnowEmber;

internal sealed record PublicArticle(string Title, string Text);

// Used only after an explicit capture or read request. The browser's credentials
// and the current Windows proxy are deliberately outside this request path.
internal sealed class PublicArticleReader
{
    private const int MaximumResponseBytes = 2 * 1024 * 1024;
    private const int MaximumBodyLength = 20_000;
    private const int MaximumRedirects = 3;
    private const string WeChatHost = "mp.weixin.qq.com";

    private static readonly HashSet<string> PrivateHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "chatgpt.com", "chat.openai.com", "claude.ai", "gemini.google.com", "copilot.microsoft.com",
        "perplexity.ai", "chat.deepseek.com", "kimi.com", "doubao.com", "grok.com",
        "mail.google.com", "outlook.live.com", "outlook.office.com", "wx.qq.com", "web.wechat.com"
    };

    private static readonly string[] PrivateSuffixes =
    [
        ".local", ".localhost", ".internal", ".intranet", ".lan", ".home.arpa",
        ".test", ".example", ".invalid", ".onion"
    ];

    private static readonly HashSet<string> PrivatePathSegments = new(StringComparer.OrdinalIgnoreCase)
    {
        "account", "accounts", "admin", "auth", "authorize", "captcha", "cgi-bin", "dashboard",
        "inbox", "login", "logout", "mail", "oauth", "password-reset", "reset-password",
        "settings", "sign-in", "signin", "verification", "verify"
    };

    private static readonly HashSet<string> ArticleParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "id", "article", "article_id", "articleid", "storyid", "story", "p", "page", "post",
        "post_id", "tid", "cid", "itemid", "newsid", "aid", "mid", "lang", "locale"
    };

    private static readonly HashSet<string> TrackingParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "fbclid", "gclid", "dclid", "igshid", "msclkid", "ref", "ref_src", "source"
    };

    private static readonly HashSet<string> CommunityTrackingParameters = new(StringComparer.OrdinalIgnoreCase)
    {
        "spm", "from", "biz_id", "request_id", "share_source", "sharefrom", "sharetype", "shareid",
        "share_token", "sharer_shareinfo", "sharer_shareinfo_first", "depth_1-utm_source", "vd_source", "enter_from",
        "ops_request_misc", "ops_request_id"
    };

    private static readonly HashSet<string> WeChatParameters = new(StringComparer.Ordinal)
    {
        "__biz", "mid", "idx", "sn"
    };

    private static readonly HashSet<string> SkippedElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "script", "style", "noscript", "iframe", "template", "svg", "canvas", "object",
        "form", "button", "input", "textarea", "select", "option", "label", "nav", "footer", "aside"
    };

    private static readonly HashSet<string> BlockElements = new(StringComparer.OrdinalIgnoreCase)
    {
        "p", "div", "section", "article", "main", "br", "li", "ol", "ul", "dl", "dt", "dd",
        "blockquote", "pre", "tr", "td", "figcaption", "h1", "h2", "h3", "h4", "h5", "h6"
    };

    private static readonly string[] BlockedTitles =
    [
        "access denied", "just a moment", "attention required", "verify you are human",
        "checking your browser", "security verification", "authentication required",
        "verification required", "sign in to continue", "please log in",
        "访问受限", "访问异常", "访问过于频繁", "安全验证", "请完成验证", "请在微信客户端打开",
        "请在微信中打开", "请登录后", "此内容因违规", "内容已被删除", "该内容已被发布者删除"
    ];

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        UseProxy = false,
        ConnectTimeout = TimeSpan.FromSeconds(4),
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        MaxResponseHeadersLength = 32,
        ConnectCallback = ConnectPublic
    })
    {
        Timeout = Timeout.InfiniteTimeSpan
    };

    internal static bool IsEligible(string? url) => RequestUri(url) is not null;

    internal static bool HasSiteArticleAdaptation(string? url) => RequestUri(url) is { } address &&
        TechnicalCommunityArticles.IsSupportedPage(address);

    internal async Task<PublicArticle?> Read(string url, CancellationToken cancellationToken = default, TimeSpan? timeout = null)
    {
        if (RequestUri(url) is not { } address) return null;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(timeout ?? TimeSpan.FromSeconds(8));
        var token = budget.Token;
        try
        {
            for (var redirect = 0; redirect <= MaximumRedirects; redirect++)
            {
                using var request = new HttpRequestMessage(HttpMethod.Get, address);
                request.Headers.UserAgent.ParseAdd("TranSnowEmber/1.0");
                request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml");
                using var response = await Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, token).ConfigureAwait(false);
                if (response.StatusCode is HttpStatusCode.MovedPermanently or HttpStatusCode.Found or
                    HttpStatusCode.SeeOther or HttpStatusCode.TemporaryRedirect or HttpStatusCode.PermanentRedirect)
                {
                    if (response.Headers.Location is not { } location ||
                        !Uri.TryCreate(address, location, out var next) ||
                        RequestUri(next.AbsoluteUri) is not { } allowed)
                        return null;
                    address = allowed;
                    continue;
                }

                var mediaType = response.Content.Headers.ContentType;
                if (!response.IsSuccessStatusCode ||
                    mediaType?.MediaType is not ("text/html" or "application/xhtml+xml") ||
                    response.Content.Headers.ContentLength > MaximumResponseBytes)
                    return null;

                using var body = await response.Content.ReadAsStreamAsync(token).ConfigureAwait(false);
                using var payload = new MemoryStream();
                var buffer = new byte[16 * 1024];
                while (true)
                {
                    var read = await body.ReadAsync(buffer, token).ConfigureAwait(false);
                    if (read == 0) break;
                    if (payload.Length + read > MaximumResponseBytes) return null;
                    payload.Write(buffer, 0, read);
                }

                payload.Position = 0;
                using var reader = new StreamReader(payload, Charset(mediaType.CharSet), detectEncodingFromByteOrderMarks: true);
                var html = await reader.ReadToEndAsync(token).ConfigureAwait(false);
                return Parse(address, html);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
        catch (Exception error) when (error is HttpRequestException or IOException or OperationCanceledException or SocketException)
        {
            // An unavailable public page can still be recorded as a link or manually pasted.
        }
        return null;
    }

    internal static Uri? RequestUri(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 4096 ||
            !Uri.TryCreate(url, UriKind.Absolute, out var address) ||
            address.Scheme != Uri.UriSchemeHttps || !address.IsDefaultPort ||
            address.UserInfo.Length != 0 || address.HostNameType != UriHostNameType.Dns)
            return null;

        var host = address.IdnHost.TrimEnd('.');
        if (!IsPublicHostname(host)) return null;
        var path = Uri.UnescapeDataString(address.AbsolutePath);
        if (path.Any(character => char.IsControl(character) || character == '\\')) return null;

        bool weChat = host.Equals(WeChatHost, StringComparison.OrdinalIgnoreCase);
        bool weChatShort = weChat && path.StartsWith("/s/", StringComparison.Ordinal) &&
            path.Length is > 3 and <= 131 && path[3..].All(IsSimpleValueCharacter);
        if (weChat && !weChatShort && path != "/s") return null;
        if (!weChat && path.Split('/', StringSplitOptions.RemoveEmptyEntries).Any(PrivatePathSegments.Contains))
            return null;
        if (weChatShort) return new UriBuilder(address) { Host = host, Fragment = "", Query = "" }.Uri;

        var supportedCommunityPage = TechnicalCommunityArticles.IsSupportedPage(address);
        if (TechnicalCommunityArticles.IsKnownSite(address) && !supportedCommunityPage) return null;
        var stackQuestion = supportedCommunityPage && path.StartsWith("/questions/", StringComparison.Ordinal) &&
            (host.Equals("stackoverflow.com", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".stackoverflow.com", StringComparison.OrdinalIgnoreCase) ||
                host.EndsWith(".stackexchange.com", StringComparison.OrdinalIgnoreCase) ||
                host is "superuser.com" or "askubuntu.com" or "serverfault.com");

        var parameters = new Dictionary<string, string>(weChat ? StringComparer.Ordinal : StringComparer.OrdinalIgnoreCase);
        foreach (var parameter in address.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = parameter.Split('=', 2);
            var name = Uri.UnescapeDataString(pair[0]);
            if (weChat ? !WeChatParameters.Contains(name) :
                name.StartsWith("utm_", StringComparison.OrdinalIgnoreCase) || TrackingParameters.Contains(name) ||
                (stackQuestion && name.Equals("answertab", StringComparison.OrdinalIgnoreCase)) ||
                (supportedCommunityPage && CommunityTrackingParameters.Contains(name)))
                continue;
            if (!weChat && !ArticleParameters.Contains(name)) return null;

            var value = pair.Length == 2 ? Uri.UnescapeDataString(pair[1]) : "";
            if (value.Length is < 1 or > 128 || !value.All(character => IsSimpleValueCharacter(character) ||
                (weChat && name == "__biz" && character is '+' or '/' or '=')) || !parameters.TryAdd(name, value))
                return null;
        }

        if (weChat && (!parameters.ContainsKey("__biz") ||
            !parameters.TryGetValue("mid", out var mid) || !mid.All(char.IsAsciiDigit) ||
            !parameters.TryGetValue("idx", out var index) || !index.All(char.IsAsciiDigit)))
            return null;
        if (!weChat && path == "/" && !parameters.Keys.Any(key => key is not ("lang" or "locale" or "page")))
            return null;

        return new UriBuilder(address)
        {
            Host = host,
            Fragment = "",
            Query = string.Join("&", parameters.Select(parameter =>
                Uri.EscapeDataString(parameter.Key) + "=" + Uri.EscapeDataString(parameter.Value)))
        }.Uri;
    }

    private static bool IsSimpleValueCharacter(char character) =>
        char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.' or '~';

    private static bool IsPublicHostname(string host) =>
        host.Contains('.') && host.Length <= 253 &&
        !PrivateHosts.Any(privateHost => host.Equals(privateHost, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + privateHost, StringComparison.OrdinalIgnoreCase)) &&
        !PrivateSuffixes.Any(suffix => host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)) &&
        host.Split('.').All(label => label.Length is > 0 and <= 63 &&
            char.IsAsciiLetterOrDigit(label[0]) && char.IsAsciiLetterOrDigit(label[^1]) &&
            label.All(character => char.IsAsciiLetterOrDigit(character) || character == '-'));

    private static async ValueTask<Stream> ConnectPublic(SocketsHttpConnectionContext context, CancellationToken token)
    {
        var host = context.DnsEndPoint.Host;
        if (context.DnsEndPoint.Port != 443 || !IsPublicHostname(host))
            throw new HttpRequestException("This article target is not a public HTTPS host.");
        var addresses = await Dns.GetHostAddressesAsync(host, token).ConfigureAwait(false);
        // Refuse mixed answers and connect using the validated address rather than
        // resolving the name again. TLS still verifies the original hostname.
        if (addresses.Length == 0 || addresses.Any(address => !IsPublicAddress(address)))
            throw new HttpRequestException("This article target does not resolve exclusively to public addresses.");
        foreach (var address in addresses.Take(8))
        {
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            try
            {
                await socket.ConnectAsync(new IPEndPoint(address, 443), token).ConfigureAwait(false);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch (SocketException) { socket.Dispose(); }
            catch
            {
                socket.Dispose();
                throw;
            }
        }
        throw new HttpRequestException("The public article server could not be reached.");
    }

    internal static bool IsPublicAddress(IPAddress address)
    {
        if (address.IsIPv4MappedToIPv6) return IsPublicAddress(address.MapToIPv4());
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            int first = bytes[0], second = bytes[1], third = bytes[2];
            return first is > 0 and < 224 and not (10 or 127) &&
                !(first == 100 && second is >= 64 and <= 127) &&
                !(first == 169 && second == 254) &&
                !(first == 172 && second is >= 16 and <= 31) &&
                !(first == 192 && (second == 168 || second == 0 && third is 0 or 2 || second == 88 && third == 99)) &&
                !(first == 198 && (second is 18 or 19 || second == 51 && third == 100)) &&
                !(first == 203 && second == 0 && third == 113);
        }

        return address.AddressFamily == AddressFamily.InterNetworkV6 && address.ScopeId == 0 &&
            (bytes[0] & 0xe0) == 0x20 &&
            !(bytes[0] == 0x20 && (bytes[1] == 2 ||
                bytes[1] == 1 && (bytes[2] < 2 || bytes[2] == 0x0d && bytes[3] == 0xb8))) &&
            !(bytes[0] == 0x3f && bytes[1] == 0xff);
    }

    private static Encoding Charset(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return Encoding.UTF8;
        var charset = name.Trim('"', '\'', ' ');
        try { return CodePagesEncodingProvider.Instance.GetEncoding(charset) ?? Encoding.GetEncoding(charset); }
        catch (ArgumentException) { return Encoding.UTF8; }
    }

    internal static PublicArticle? Parse(Uri address, string html)
    {
        if (html.Length == 0 || html.Length > MaximumResponseBytes) return null;
        var document = new HtmlDocument { OptionMaxNestedChildNodes = 160 };
        try { document.LoadHtml(html); }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException) { return null; }
        var page = document.DocumentNode;
        if (page.SelectSingleNode("//*[@id='challenge-form' or @id='cf-challenge-running' or @id='paywall' or @id='login-wall']") is not null ||
            Meta(page, "isAccessibleForFree")?.Equals("false", StringComparison.OrdinalIgnoreCase) == true)
            return null;

        bool weChat = address.IdnHost.Equals(WeChatHost, StringComparison.OrdinalIgnoreCase);
        var url = address.AbsoluteUri;
        if (TechnicalCommunityArticles.IsKnownSite(address) && !TechnicalCommunityArticles.IsSupportedPage(address))
            return null;

        var pageTitle = ReadText(page.SelectSingleNode("//head/title"), 320);
        var title = weChat ? ReadText(page.SelectSingleNode("//*[@id='activity-name']"), 320) : "";
        if (title.Length == 0) title = ReadTextValue(Meta(page, "og:title"), 320);
        if (title.Length == 0) title = pageTitle;
        if (BlockedTitles.Any(marker => title.Contains(marker, StringComparison.OrdinalIgnoreCase) ||
            pageTitle.Contains(marker, StringComparison.OrdinalIgnoreCase))) return null;

        PublicArticle? CreateArticle(string body, int minimum)
        {
            var cleanTitle = CaptureContentCleaner.CleanTitle(title, url);
            var cleanBody = CaptureContentCleaner.CleanExcerpt(body, url, cleanTitle);
            return Sufficient(cleanBody, minimum) ? new PublicArticle(cleanTitle, cleanBody) : null;
        }

        if (weChat)
        {
            // Published WeChat articles use this root. Its initial inline
            // visibility can be controlled by the client, even for public pages.
            var article = page.SelectSingleNode("//*[@id='js_content']");
            if (article is null || HasHiddenAncestor(article)) return null;
            var body = ReadText(article, MaximumBodyLength, ignoreRootVisibility: true);
            return CreateArticle(body, 24);
        }

        var adapted = TechnicalCommunityArticles.FindBodies(page, address);
        if (adapted.Count > 0)
        {
            var body = new StringBuilder();
            foreach (var node in adapted.Where(node => !HasHiddenAncestor(node)))
            {
                var text = ReadText(node, MaximumBodyLength - body.Length - (body.Length == 0 ? 0 : 1));
                if (text.Length == 0) continue;
                if (body.Length > 0) body.Append('\n');
                body.Append(text);
                if (body.Length >= MaximumBodyLength) break;
            }
            if (CreateArticle(body.ToString(), 48) is { } communityArticle)
                return communityArticle;
        }

        var content = page.SelectSingleNode("//*[@itemprop='articleBody']");
        if (content is not null && !HasHiddenAncestor(content))
        {
            if (CreateArticle(ReadText(content, MaximumBodyLength), 48) is { } metadataArticle)
                return metadataArticle;
        }

        var articles = (page.SelectNodes("//article[not(ancestor::article)]")?.AsEnumerable() ?? [])
            .Where(article => !HasHiddenAncestor(article)).Take(10).ToArray();
        if (articles.Length == 1)
        {
            var article = articles[0];
            if (title.Length == 0) title = ReadText(article.SelectSingleNode(".//h1"), 320);
            return CreateArticle(ReadText(article, MaximumBodyLength), 48);
        }

        if (articles.Length == 0 && Meta(page, "og:type")?.Equals("article", StringComparison.OrdinalIgnoreCase) == true)
        {
            var main = page.SelectSingleNode("//main");
            if (main is null || HasHiddenAncestor(main)) return null;
            return CreateArticle(ReadText(main, MaximumBodyLength), 80);
        }
        return null;
    }

    private static string? Meta(HtmlNode page, string property) =>
        page.SelectSingleNode($"//head/meta[@property='{property}' or @name='{property}' or @itemprop='{property}']")
            ?.GetAttributeValue("content", "");

    private static bool Sufficient(string text, int minimum) => text.Length >= minimum &&
        text.Any(char.IsLetterOrDigit) && !BlockedTitles.Any(marker =>
            text.Length < 600 && text.Contains(marker, StringComparison.OrdinalIgnoreCase));

    private static bool HasHiddenAncestor(HtmlNode node) => node.Ancestors().Any(parent => IsSkipped(parent, false));

    private static string ReadText(HtmlNode? root, int maximum, bool ignoreRootVisibility = false)
    {
        if (root is null || maximum <= 0) return "";
        var content = new StringBuilder();
        int visited = 0;
        Read(root, 0, preserveWhitespace: false);
        return content.ToString().Trim();

        void Read(HtmlNode node, int depth, bool preserveWhitespace)
        {
            if (content.Length >= maximum || ++visited > 16_000 || depth > 160) return;
            if (node is HtmlTextNode line)
            {
                Add(line.Text, preserveWhitespace);
                return;
            }
            if (node.NodeType != HtmlNodeType.Element ||
                IsSkipped(node, ignoreRootVisibility && depth == 0)) return;
            bool block = BlockElements.Contains(node.Name);
            if (block) NewLine();
            preserveWhitespace |= node.Name == "pre";
            foreach (var child in node.ChildNodes)
            {
                if (visited >= 16_000 || content.Length >= maximum) break;
                Read(child, depth + 1, preserveWhitespace);
            }
            if (block) NewLine();
        }

        void Add(string value, bool preserveWhitespace)
        {
            foreach (char character in HtmlEntity.DeEntitize(value).ReplaceLineEndings("\n"))
            {
                if (content.Length >= maximum) break;
                if (preserveWhitespace && character is '\n' or '\t') content.Append(character);
                else if (!preserveWhitespace && char.IsWhiteSpace(character))
                {
                    if (content.Length > 0 && content[^1] is not (' ' or '\n')) content.Append(' ');
                }
                else if (!char.IsControl(character)) content.Append(character);
            }
        }

        void NewLine()
        {
            if (content.Length == 0 || content.Length >= maximum) return;
            if (content[^1] == ' ') content.Length--;
            if (content.Length > 0 && content[^1] != '\n') content.Append('\n');
        }
    }

    private static string ReadTextValue(string? value, int maximum)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var normalized = string.Join(" ", HtmlEntity.DeEntitize(value).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return normalized.Length > maximum ? normalized[..maximum].TrimEnd() : normalized;
    }

    private static bool IsSkipped(HtmlNode node, bool ignoreVisibility)
    {
        var role = node.GetAttributeValue("role", "").ToLowerInvariant();
        if (SkippedElements.Contains(node.Name) || role is "textbox" or "navigation" or "search" or "toolbar" ||
            !node.GetAttributeValue("contenteditable", "false").Equals("false", StringComparison.OrdinalIgnoreCase))
            return true;
        if (node.Attributes["hidden"] is not null ||
            node.GetAttributeValue("aria-hidden", "").Equals("true", StringComparison.OrdinalIgnoreCase)) return true;
        var style = node.GetAttributeValue("style", "");
        if (style.Length == 0) return false;
        var compact = string.Concat(style.Where(character => !char.IsWhiteSpace(character)));
        return compact.Contains("display:none", StringComparison.OrdinalIgnoreCase) ||
            !ignoreVisibility && compact.Contains("visibility:hidden", StringComparison.OrdinalIgnoreCase);
    }
}
