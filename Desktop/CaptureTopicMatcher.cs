using System.Text;

namespace TranSnowEmber;

internal static class CaptureTopicMatcher
{
    private static readonly KnownTopic[] KnownTopics =
    [
        new("Git", ["Git"], ["git-scm.com", "git-scm.org"]),
        new("GitHub", ["GitHub"], []),
        new("Docker", ["Docker"], ["docs.docker.com"]),
        new("Kubernetes", ["Kubernetes", "K8s"], ["kubernetes.io"]),
        new("知识图谱", ["知识图谱", "Knowledge Graph"], []),
        new("RAG", ["RAG", "检索增强生成", "Retrieval Augmented Generation"], []),
        new("Neo4j", ["Neo4j"], ["neo4j.com"]),
        new("BERT", ["BERT"], []),
        new("RoBERTa", ["RoBERTa"], []),
        new("Sentence-BERT", ["Sentence-BERT", "SBERT"], ["sbert.net"]),
        new("MacBERT", ["MacBERT"], []),
        new("TF-IDF", ["TF-IDF", "词频逆文档频率"], []),
        new("Ollama", ["Ollama"], ["ollama.com"]),
        new("SQLite", ["SQLite"], ["sqlite.org"]),
        new("WPF", ["WPF", "Windows Presentation Foundation"], []),
        new(".NET", [".NET", "dotnet"], ["dotnet.microsoft.com"]),
        new("C#", ["C#", "CSharp"], []),
        new("Python", ["Python"], ["python.org"]),
        new("JavaScript", ["JavaScript"], []),
        new("TypeScript", ["TypeScript"], ["typescriptlang.org"]),
        new("React", ["React", "React.js", "ReactJS"], ["react.dev"]),
        new("Vue", ["Vue", "Vue.js", "VueJS"], ["vuejs.org"]),
        new("Redis", ["Redis"], ["redis.io"]),
        new("MySQL", ["MySQL"], ["mysql.com"]),
        new("Zotero", ["Zotero"], ["zotero.org"])
    ];

    // Prefer the visible title and address. Use an existing topic from the body
    // only when it is the sole topic supported by multiple substantive lines.
    internal static string? Match(
        string? title,
        string? url,
        IEnumerable<string> availableTopics,
        string? originalText = null)
    {
        var heading = Normalize(title, 512);
        Uri.TryCreate(url, UriKind.Absolute, out var address);
        var isWebPage = address?.Scheme is "http" or "https";
        var path = isWebPage
            ? Normalize(Uri.UnescapeDataString(address!.AbsolutePath), 1024)
            : string.Empty;
        var host = isWebPage ? address!.IdnHost : string.Empty;
        var candidates = Candidates(availableTopics, heading)
            .Select(topic => new Evidence(topic, ReadHeading(heading, topic.Terms)))
            .ToArray();
        var headingMatches = candidates.Select(candidate => candidate.Heading)
            .Where(match => match.Score > 0)
            .ToArray();

        var bodyLines = Normalize(originalText, 6000)
            .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(line => line.Length >= 12 && !IsBoilerplate(line))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(20)
            .ToArray();

        var scored = candidates.Select(candidate =>
        {
            var titleScore = headingMatches.Any(other => ContainsLongerTitleMatch(other, candidate.Heading))
                ? 0
                : candidate.Heading.Score;
            var pathScore = candidate.Topic.Terms.Any(term => FindTerm(path, term) >= 0) ? 5 : 0;
            var hostScore = candidate.Topic.Hosts.Any(domain => IsDomain(host, domain)) ? 6 : 0;
            var pageScore = titleScore + pathScore + hostScore;
            var bodyScore = bodyLines.Count(line =>
                candidate.Topic.Terms.Any(term => FindTerm(line, term) >= 0));

            return (candidate.Topic.Name, candidate.Topic.Exists, PageScore: pageScore, BodyScore: bodyScore,
                Score: pageScore + Math.Min(bodyScore, 3) + (candidate.Topic.Exists ? 1 : 0));
        }).ToArray();
        var ranked = scored.Where(candidate => candidate.PageScore >= 5)
            .OrderByDescending(candidate => candidate.Score).Take(2).ToArray();

        if (ranked.Length == 0)
        {
            var fromBody = scored.Where(candidate => candidate.BodyScore >= 2).Take(2).ToArray();
            return fromBody.Length == 1 && fromBody[0].Exists ? fromBody[0].Name : null;
        }

        return ranked.Length == 1 || ranked[0].Score - ranked[1].Score >= 3
            ? ranked[0].Name
            : null;
    }

    private static IEnumerable<Topic> Candidates(IEnumerable<string> availableTopics, string heading)
    {
        var existing = availableTopics
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .Select(value => (Name: value.Trim(), Term: Normalize(value, 160)))
            .DistinctBy(value => value.Term, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        var aliasKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var known in KnownTopics)
        {
            aliasKeys.UnionWith(known.Terms);
            var local = existing
                .Where(value => known.Terms.Contains(value.Term, StringComparer.OrdinalIgnoreCase))
                .OrderByDescending(value => ReadHeading(heading, [value.Term]).Score)
                .FirstOrDefault();
            yield return new Topic(local.Name ?? known.Name, known.Terms, known.Hosts, local.Name is not null);
        }

        foreach (var local in existing.Where(value => !aliasKeys.Contains(value.Term)))
        {
            yield return new Topic(local.Name, [local.Term], [], true);
        }
    }

    private static HeadingMatch ReadHeading(string heading, string[] terms)
    {
        var best = new HeadingMatch(-1, 0, 0);
        foreach (var term in terms)
        {
            var start = FindTerm(heading, term);
            if (start < 0)
            {
                continue;
            }

            var score = heading.Equals(term, StringComparison.OrdinalIgnoreCase) ? 12
                : heading[..start].All(character => char.IsWhiteSpace(character) || char.IsPunctuation(character)) ? 9
                : 7;
            if (score > best.Score || (score == best.Score && term.Length > best.Length))
            {
                best = new HeadingMatch(start, term.Length, score);
            }
        }

        return best;
    }

    private static bool ContainsLongerTitleMatch(HeadingMatch outer, HeadingMatch inner) =>
        inner.Score > 0 && outer.Length > inner.Length &&
        outer.Start <= inner.Start && outer.Start + outer.Length >= inner.Start + inner.Length;

    private static int FindTerm(string value, string term)
    {
        if (term.Length == 0)
        {
            return -1;
        }

        for (var offset = 0; offset <= value.Length - term.Length;)
        {
            var index = value.IndexOf(term, offset, StringComparison.OrdinalIgnoreCase);
            if (index < 0)
            {
                break;
            }

            var end = index + term.Length;
            var needsStartBoundary = char.IsAsciiLetterOrDigit(term[0]) || term[0] == '.';
            var needsEndBoundary = char.IsAsciiLetterOrDigit(term[^1]) || term[^1] is '#' or '+';
            if ((!needsStartBoundary || index == 0 || !char.IsAsciiLetterOrDigit(value[index - 1])) &&
                (!needsEndBoundary || end == value.Length || !char.IsAsciiLetterOrDigit(value[end])))
            {
                return index;
            }

            offset = index + 1;
        }

        return -1;
    }

    private static bool IsDomain(string host, string domain) =>
        host.Equals(domain, StringComparison.OrdinalIgnoreCase) ||
        host.EndsWith("." + domain, StringComparison.OrdinalIgnoreCase);

    private static bool IsBoilerplate(string line) =>
        line.StartsWith("相关阅读", StringComparison.Ordinal) ||
        line.StartsWith("相关推荐", StringComparison.Ordinal) ||
        line.StartsWith("导航", StringComparison.Ordinal) ||
        line.StartsWith("http", StringComparison.OrdinalIgnoreCase) ||
        line.StartsWith("related articles", StringComparison.OrdinalIgnoreCase);

    private static string Normalize(string? value, int limit)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        value = value.Trim();
        if (value.Length > limit)
        {
            value = value[..(char.IsHighSurrogate(value[limit - 1]) ? limit - 1 : limit)];
        }

        try
        {
            return value.Normalize(NormalizationForm.FormKC);
        }
        catch (ArgumentException)
        {
            return value;
        }
    }

    private sealed record KnownTopic(string Name, string[] Terms, string[] Hosts);
    private sealed record Topic(string Name, string[] Terms, string[] Hosts, bool Exists);
    private sealed record Evidence(Topic Topic, HeadingMatch Heading);
    private readonly record struct HeadingMatch(int Start, int Length, int Score);
}
