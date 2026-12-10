using System.Text.RegularExpressions;

namespace TranSnowEmber;

internal static class CaptureContentCleaner
{
    private enum Site
    {
        Other, WeChat, Zhihu, Bilibili, Csdn, Juejin, Jianshu, Weibo, YouTube,
        Cnblogs, SegmentFault, OsChina, V2Ex, TencentCloud, Aliyun, Tech51Cto, InfoQ,
        GitHub, StackOverflow, StackExchange, Mdn, MicrosoftLearn, Dev, HackerNews, Gitee, ArXiv
    }

    private static readonly char[] TitleDividers = ['-', '—', '–', '·', '|', '｜', '_'];
    private static readonly Regex LabeledNotificationPrefix = new(
        @"\A[\(（\[【]\s*\d{1,4}[+＋]?\s*(?:封(?:未读)?私信|条(?:未读)?(?:消息|通知|私信|回复)|个(?:新)?通知|(?:unread\s+)?(?:messages?|notifications?))(?:\s*[/／,，·]\s*\d{1,4}[+＋]?\s*(?:封(?:未读)?私信|条(?:未读)?(?:消息|通知|私信|回复)|个(?:新)?通知|(?:unread\s+)?(?:messages?|notifications?)))*\s*[\)）\]】]\s*",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);
    private static readonly Regex UnlabeledOverflowPrefix = new(
        @"\A[\(（\[【]\s*\d{1,3}[+＋]\s*[\)）\]】]\s*",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex WeChatDate = new(
        @"\A(?:发布于\s*)?(?:20\d{2}\s*年\s*\d{1,2}\s*月\s*\d{1,2}\s*日|20\d{2}-\d{1,2}-\d{1,2})(?:\s+\d{1,2}:\d{2}(?::\d{2})?)?(?:\s*(?:北京时间|GMT[+-]\d{1,2}))?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex Counter = new(
        @"\A\d{1,9}(?:[.．]\d{1,3})?(?:\s*(?:万|亿|千|k))?[+＋]?\z",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase | RegexOptions.NonBacktracking);

    private static readonly HashSet<string> Regions = new(StringComparer.Ordinal)
    {
        "北京", "天津", "上海", "重庆", "河北", "山西", "辽宁", "吉林", "黑龙江",
        "江苏", "浙江", "安徽", "福建", "江西", "山东", "河南", "湖北", "湖南",
        "广东", "海南", "四川", "贵州", "云南", "陕西", "甘肃", "青海", "台湾",
        "内蒙古", "广西", "西藏", "宁夏", "新疆", "香港", "澳门", "海外"
    };
    private static readonly HashSet<string> CounterLabels = new(StringComparer.Ordinal)
    {
        "赞同", "评论", "条评论", "收藏", "点赞", "分享", "阅读", "阅读量", "在看", "转发",
        "喜欢", "投币", "播放", "弹幕", "阅读原文", "打开 App", "打开APP"
    };
    private static readonly HashSet<string> FooterControls = new(StringComparer.Ordinal)
    {
        "继续滑动看下一个", "向上滑动看下一个", "微信扫一扫", "微信扫一扫关注该公众号",
        "微信扫一扫使用小程序", "用微信扫码",
        "切换模式", "写回答", "查看全部评论", "查看全部回答",
        "展开阅读全文", "打开 App", "打开APP"
    };

    public static string CleanTitle(string title, string? url = null)
    {
        title = title.Trim();
        var site = SourceSite(url);
        if (site == Site.Other || title.Length == 0) return title;

        var clean = StripSiteSuffix(title, site);
        var prefix = LabeledNotificationPrefix.Match(clean);
        if (!prefix.Success) prefix = UnlabeledOverflowPrefix.Match(clean);
        if (prefix.Success && prefix.Length < clean.Length)
            clean = clean[prefix.Length..].Trim();
        return clean.Length == 0 ? title : clean;
    }

    public static string CleanExcerpt(string text, string? url = null, string? title = null)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var site = SourceSite(url);
        if (site == Site.Other) return text;

        var original = text.ReplaceLineEndings("\n").Split('\n');
        var lines = original.Select(line => line.Trim()).ToArray();
        int start = 0, end = lines.Length;
        while (start < end && lines[start].Length == 0) start++;
        while (end > start && lines[end - 1].Length == 0) end--;

        if (site == Site.WeChat)
            start = WeChatBodyStart(lines, start, end, title, url);
        while (start < end && FooterControls.Contains(lines[start])) start++;
        while (end > start)
        {
            var last = lines[end - 1];
            if (last.Length == 0 || FooterControls.Contains(last) || IsLabeledCount(last))
                end--;
            else if (end - start >= 2 && IsCounterPair(lines[end - 2], last))
                end -= 2;
            else break;
        }

        var decorations = site == Site.WeChat ? WeChatSectionDecorations(lines, start, end) : [];
        return string.Join("\n", Enumerable.Range(start, end - start).Where(index => !decorations.Contains(index))
            .Select(index => original[index]));
    }

    private static Site SourceSite(string? url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme is not ("http" or "https"))
            return Site.Other;
        var host = address.IdnHost.TrimEnd('.');
        if (host.Equals("mp.weixin.qq.com", StringComparison.OrdinalIgnoreCase)) return Site.WeChat;
        if (On("zhihu.com")) return Site.Zhihu;
        if (On("bilibili.com")) return Site.Bilibili;
        if (On("csdn.net")) return Site.Csdn;
        if (On("juejin.cn")) return Site.Juejin;
        if (On("jianshu.com")) return Site.Jianshu;
        if (On("weibo.com") || On("weibo.cn")) return Site.Weibo;
        if (On("youtube.com") || On("youtu.be")) return Site.YouTube;
        if (On("cnblogs.com")) return Site.Cnblogs;
        if (On("segmentfault.com")) return Site.SegmentFault;
        if (On("oschina.net")) return Site.OsChina;
        if (On("v2ex.com")) return Site.V2Ex;
        if (On("cloud.tencent.com")) return Site.TencentCloud;
        if (On("developer.aliyun.com")) return Site.Aliyun;
        if (On("51cto.com")) return Site.Tech51Cto;
        if (On("infoq.cn") || On("infoq.com")) return Site.InfoQ;
        if (On("github.com")) return Site.GitHub;
        if (On("stackoverflow.com")) return Site.StackOverflow;
        if (On("stackexchange.com") || On("superuser.com") || On("askubuntu.com") || On("serverfault.com")) return Site.StackExchange;
        if (On("developer.mozilla.org")) return Site.Mdn;
        if (On("learn.microsoft.com")) return Site.MicrosoftLearn;
        if (On("dev.to")) return Site.Dev;
        if (On("news.ycombinator.com")) return Site.HackerNews;
        if (On("gitee.com")) return Site.Gitee;
        if (On("arxiv.org")) return Site.ArXiv;
        return Site.Other;

        bool On(string domain) => host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);
    }

    private static string StripSiteSuffix(string title, Site site)
    {
        string[] labels = site switch
        {
            Site.WeChat => ["微信公众平台", "微信公众号"],
            Site.Zhihu => ["知乎"],
            Site.Bilibili => ["哔哩哔哩_bilibili", "哔哩哔哩", "bilibili"],
            Site.Csdn => ["CSDN博客", "CSDN 博客", "CSDN"],
            Site.Juejin => ["稀土掘金", "掘金"],
            Site.Jianshu => ["简书"],
            Site.Weibo => ["微博"],
            Site.YouTube => ["YouTube"],
            Site.Cnblogs => ["博客园", "CNBlogs"],
            Site.SegmentFault => ["SegmentFault 思否", "SegmentFault", "思否"],
            Site.OsChina => ["OSCHINA 中文开源技术交流社区", "OSCHINA", "开源中国"],
            Site.V2Ex => ["V2EX"],
            Site.TencentCloud => ["腾讯云开发者社区", "腾讯云"],
            Site.Aliyun => ["阿里云开发者社区", "阿里云"],
            Site.Tech51Cto => ["51CTO技术博客", "51CTO博客", "51CTO"],
            Site.InfoQ => ["InfoQ 写作社区", "InfoQ"],
            Site.GitHub => ["GitHub"],
            Site.StackOverflow => ["Stack Overflow"],
            Site.StackExchange => ["Stack Exchange", "Super User", "Ask Ubuntu", "Server Fault"],
            Site.Mdn => ["MDN Web Docs", "MDN"],
            Site.MicrosoftLearn => ["Microsoft Learn"],
            Site.Dev => ["DEV Community", "DEV"],
            Site.HackerNews => ["Hacker News"],
            Site.Gitee => ["Gitee.com", "Gitee", "码云"],
            Site.ArXiv => ["arXiv.org", "arXiv"],
            _ => []
        };
        foreach (var label in labels)
        {
            if (!title.EndsWith(label, StringComparison.OrdinalIgnoreCase)) continue;
            var prefix = title[..^label.Length].TrimEnd();
            if (prefix.Length >= 2 && TitleDividers.Contains(prefix[^1]))
                return prefix[..^1].TrimEnd();
        }
        return title;
    }

    private static int WeChatBodyStart(string[] lines, int start, int end, string? title, string? url)
    {
        var hasTitle = start < end && !string.IsNullOrWhiteSpace(title) &&
            string.Equals(CleanTitle(lines[start], url), CleanTitle(title, url), StringComparison.Ordinal);
        var begin = hasTitle ? start + 1 : start;
        for (int index = begin; index < Math.Min(end, begin + 4); index++)
        {
            if (!WeChatDate.IsMatch(lines[index])) continue;
            if (!hasTitle && !Enumerable.Range(index + 1, Math.Min(4, end - index - 1))
                .Any(candidate => lines[candidate] is "原创" or "转载" or "微信公众平台"))
                break;
            if (!OnlyBylineBefore(lines, begin, index)) break;

            int body = index + 1;
            while (body < end && body < index + 6 &&
                (lines[body].Length == 0 || IsWeChatMetadata(lines[body]))) body++;
            return body;
        }
        return start;
    }

    private static bool OnlyBylineBefore(string[] lines, int start, int end) =>
        Enumerable.Range(start, end - start).All(index =>
            lines[index].Length <= 28 && !lines[index].Any(character => "。！？!?：:；;《》[]【】".Contains(character)));

    private static bool IsWeChatMetadata(string line)
    {
        if (line is "原创" or "转载" or "微信公众平台") return true;
        if (line.StartsWith("发表于", StringComparison.Ordinal)) line = line[3..].TrimStart();
        return Regions.Contains(line) || Regions.Contains(line.TrimEnd('省', '市'));
    }

    private static HashSet<int> WeChatSectionDecorations(string[] lines, int start, int end)
    {
        var decorations = new HashSet<int>();
        var found = new List<(int Start, int Heading, int Number)>();
        for (int index = start; index + 1 < end; index++)
        {
            var first = lines[index];
            int heading = index + 1;
            char digit;
            if (first.Length == 2 && first[0] == '0')
                digit = first[1];
            else if (first == "0" && lines[heading].Length == 1 && heading + 1 < end)
                digit = lines[heading++][0];
            else continue;
            if (digit is >= '1' and <= '9' && IsShortHeading(lines[heading]))
                found.Add((index, heading, digit - '0'));
        }
        if (found.Count >= 2 && found[0].Number == 1 &&
            found.Select(item => item.Number).SequenceEqual(Enumerable.Range(1, found.Count)))
        {
            foreach (var entry in found)
                for (int index = entry.Start; index < entry.Heading; index++) decorations.Add(index);
        }
        else if (found.Count == 1 && found[0].Start == start && found[0].Number == 1 &&
            lines[found[0].Heading] is "论文简介" or "前言" or "引言" or "内容简介")
        {
            for (int index = found[0].Start; index < found[0].Heading; index++) decorations.Add(index);
        }
        return decorations;
    }

    private static bool IsShortHeading(string line) =>
        line.Length is >= 2 and <= 32 && line.Any(char.IsLetter) &&
        !line.Any(character => "。！？!?：:；;，,".Contains(character));

    private static bool IsCounterPair(string first, string second) =>
        CounterLabels.Contains(first) && Counter.IsMatch(second) ||
        Counter.IsMatch(first) && CounterLabels.Contains(second);

    private static bool IsLabeledCount(string line)
    {
        var words = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return words.Length == 2 && IsCounterPair(words[0], words[1]);
    }
}
