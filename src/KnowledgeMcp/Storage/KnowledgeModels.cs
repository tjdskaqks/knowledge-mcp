using System.Security.Cryptography;
using System.Text;

namespace KnowledgeMcp.Storage;

public sealed record KnowledgeDocument(
    string Id,
    string Kind,
    string Title,
    string? SourceUrl,
    DateTimeOffset PublishedAt,
    string OneLineSummary,
    string Tags,
    string BodyMd,
    DateTimeOffset CollectedAt);

public sealed record KnowledgeSummary(
    string Id,
    string Kind,
    string Title,
    string PublishedAt,
    string OneLineSummary,
    string Tags,
    int EstTokens = 0,
    IReadOnlyList<string>? Headings = null);

public static class TextFormatting
{
    public const int MaxSummaryLength = 240;
    public const char HeadingsSeparator = '\u001F';
    private static readonly char[] MarkdownBulletChars = ['>', '-', '*', ' '];

    public static string NormalizeSummary(string? text, string fallback, int maxLength = MaxSummaryLength)
    {
        var candidate = CollapseWhitespace(text);
        if (string.IsNullOrEmpty(candidate))
        {
            candidate = CollapseWhitespace(fallback);
        }

        if (candidate.Length <= maxLength)
        {
            return candidate;
        }

        return maxLength <= 3
            ? candidate[..maxLength]
            : string.Concat(candidate.AsSpan(0, maxLength - 3).TrimEnd(), "...");
    }

    public static string ExtractSummaryFromMarkdown(string? markdown, string fallback, int maxLength = MaxSummaryLength)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return NormalizeSummary(fallback, fallback, maxLength);
        }

        var inFrontmatter = false;
        var lineIndex = 0;

        foreach (var rawLine in markdown.AsSpan().EnumerateLines())
        {
            var line = rawLine.Trim();
            if (lineIndex == 0 && line.SequenceEqual("---".AsSpan()))
            {
                inFrontmatter = true;
                lineIndex++;
                continue;
            }

            lineIndex++;

            if (inFrontmatter)
            {
                if (line.SequenceEqual("---".AsSpan()))
                {
                    inFrontmatter = false;
                }

                continue;
            }

            if (line.IsEmpty || line[0] == '#' || line.StartsWith("```".AsSpan(), StringComparison.Ordinal))
            {
                continue;
            }

            var cleaned = line.TrimStart(MarkdownBulletChars);
            if (!cleaned.IsEmpty)
            {
                return NormalizeSummary(cleaned.ToString(), fallback, maxLength);
            }
        }

        return NormalizeSummary(fallback, fallback, maxLength);
    }

    public static string Slugify(string input, int maxLength = 64)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return Guid.NewGuid().ToString("N")[..12];
        }

        var sb = new StringBuilder(Math.Min(input.Length, maxLength));
        var lastWasDash = false;

        foreach (var ch in input.Trim())
        {
            if (char.IsLetterOrDigit(ch))
            {
                sb.Append(char.ToLowerInvariant(ch));
                lastWasDash = false;
            }
            else if (!lastWasDash && sb.Length > 0)
            {
                sb.Append('-');
                lastWasDash = true;
            }

            if (sb.Length >= maxLength)
            {
                break;
            }
        }

        var slug = sb.ToString().Trim('-');
        return string.IsNullOrEmpty(slug) ? ComputeShortHash(input) : slug;
    }

    public static string CollapseWhitespace(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        var previousWasSpace = false;

        foreach (var ch in value.Trim())
        {
            if (char.IsWhiteSpace(ch))
            {
                if (previousWasSpace)
                {
                    continue;
                }

                sb.Append(' ');
                previousWasSpace = true;
            }
            else
            {
                sb.Append(ch);
                previousWasSpace = false;
            }
        }

        return sb.ToString();
    }

    private static string ComputeShortHash(string value)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(value));
        return Convert.ToHexStringLower(hash.AsSpan(0, 6));
    }

    public static int EstimateTokens(string? text)
        => string.IsNullOrEmpty(text) ? 0 : Math.Max(1, (text.Length + 2) / 3);

    public static string? BuildHeadingsPreview(string? markdown, int maxCount = 6)
    {
        if (string.IsNullOrWhiteSpace(markdown) || maxCount <= 0)
        {
            return null;
        }

        var headings = ExtractHeadings(markdown);
        if (headings.Count == 0)
        {
            return null;
        }

        return headings.Count <= maxCount
            ? string.Join(HeadingsSeparator, headings)
            : string.Join(HeadingsSeparator, headings.Take(maxCount));
    }

    public static IReadOnlyList<string>? ParseHeadingsPreview(string? preview)
    {
        if (string.IsNullOrEmpty(preview))
        {
            return null;
        }

        var parts = preview.Split(HeadingsSeparator, StringSplitOptions.RemoveEmptyEntries);
        return parts.Length == 0 ? null : parts;
    }

    public static IReadOnlyList<string> ExtractWikiLinks(string? markdown, int maxCount = 20)
    {
        if (string.IsNullOrWhiteSpace(markdown) || maxCount <= 0)
        {
            return [];
        }

        var links = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var inCodeFence = false;

        foreach (var rawLine in markdown.AsSpan().EnumerateLines())
        {
            var trimmed = rawLine.Trim();
            if (IsCodeFence(trimmed))
            {
                inCodeFence = !inCodeFence;
                continue;
            }

            if (inCodeFence)
            {
                continue;
            }

            var span = rawLine;
            while (!span.IsEmpty)
            {
                var open = span.IndexOf("[[".AsSpan(), StringComparison.Ordinal);
                if (open < 0)
                {
                    break;
                }

                span = span[(open + 2)..];
                var close = span.IndexOf("]]".AsSpan(), StringComparison.Ordinal);
                if (close < 0)
                {
                    break;
                }

                var target = span[..close].Trim();
                var pipeIdx = target.IndexOf('|');
                if (pipeIdx >= 0)
                {
                    target = target[..pipeIdx].Trim();
                }

                if (!target.IsEmpty && target.Length <= 120)
                {
                    var value = target.ToString();
                    if (seen.Add(value))
                    {
                        links.Add(value);
                        if (links.Count >= maxCount)
                        {
                            return links;
                        }
                    }
                }

                span = span[(close + 2)..];
            }
        }

        return links;
    }

    public static IReadOnlyList<string> ExtractHeadings(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return [];
        }

        var headings = new List<string>();
        var inCodeFence = false;

        foreach (var rawLine in markdown.AsSpan().EnumerateLines())
        {
            var trimmed = rawLine.Trim();
            if (IsCodeFence(trimmed))
            {
                inCodeFence = !inCodeFence;
                continue;
            }

            if (inCodeFence || !TryParseHeading(trimmed, out var level, out var headingText) || level < 2)
            {
                continue;
            }

            headings.Add(headingText.ToString());
        }

        return headings;
    }

    public static string? ExtractSection(string? markdown, string sectionQuery)
    {
        if (string.IsNullOrWhiteSpace(markdown) || string.IsNullOrWhiteSpace(sectionQuery))
        {
            return null;
        }

        var query = sectionQuery.Trim().TrimStart('#').Trim();
        if (query.Length == 0)
        {
            return null;
        }

        return ExtractSectionCore(markdown, query, exactMatch: true)
            ?? ExtractSectionCore(markdown, query, exactMatch: false);
    }

    private static string? ExtractSectionCore(string markdown, string query, bool exactMatch)
    {
        var sb = new StringBuilder();
        var inCodeFence = false;
        var capturing = false;
        var captureLevel = 0;

        foreach (var rawLine in markdown.AsSpan().EnumerateLines())
        {
            var trimmed = rawLine.Trim();
            if (IsCodeFence(trimmed))
            {
                inCodeFence = !inCodeFence;
                if (capturing)
                {
                    sb.Append(rawLine).Append('\n');
                }

                continue;
            }

            if (!inCodeFence && TryParseHeading(trimmed, out var level, out var headingText))
            {
                if (capturing)
                {
                    if (level <= captureLevel)
                    {
                        break;
                    }
                }
                else if (level >= 2 && MatchesHeading(headingText, query, exactMatch))
                {
                    capturing = true;
                    captureLevel = level;
                }
            }

            if (capturing)
            {
                sb.Append(rawLine).Append('\n');
            }
        }

        return capturing ? sb.ToString().TrimEnd() : null;
    }

    private static bool IsCodeFence(ReadOnlySpan<char> trimmed)
        => trimmed.StartsWith("```".AsSpan(), StringComparison.Ordinal)
            || trimmed.StartsWith("~~~".AsSpan(), StringComparison.Ordinal);

    private static bool TryParseHeading(ReadOnlySpan<char> trimmed, out int level, out ReadOnlySpan<char> text)
    {
        level = 0;
        text = default;

        if (trimmed.IsEmpty || trimmed[0] != '#')
        {
            return false;
        }

        while (level < trimmed.Length && level < 6 && trimmed[level] == '#')
        {
            level++;
        }

        if (level >= trimmed.Length || trimmed[level] != ' ')
        {
            return false;
        }

        text = trimmed[(level + 1)..].Trim().TrimEnd('#').Trim();
        return !text.IsEmpty;
    }

    private static bool MatchesHeading(ReadOnlySpan<char> headingText, string query, bool exactMatch)
        => exactMatch
            ? headingText.Equals(query.AsSpan(), StringComparison.OrdinalIgnoreCase)
            : headingText.Contains(query.AsSpan(), StringComparison.OrdinalIgnoreCase);
}
