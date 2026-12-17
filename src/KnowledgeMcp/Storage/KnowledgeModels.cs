using System.Buffers;
using System.Globalization;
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

public sealed record NoteSourceMetadata(
    string? SourceUrl,
    string PublishedAt,
    string Tags);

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
        var inCodeFence = false;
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

            if (IsCodeFence(line))
            {
                inCodeFence = !inCodeFence;
                continue;
            }

            if (inCodeFence || line.IsEmpty || line[0] == '#')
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

        // Zero-allocation fast path when already trimmed and normalized to single ASCII spaces.
        var span = value.AsSpan();
        var needsNormalize = char.IsWhiteSpace(span[0]) || char.IsWhiteSpace(span[^1]);
        if (!needsNormalize)
        {
            var prevSpace = false;
            for (var i = 0; i < span.Length; i++)
            {
                var ch = span[i];
                if (char.IsWhiteSpace(ch))
                {
                    if (ch != ' ' || prevSpace)
                    {
                        needsNormalize = true;
                        break;
                    }

                    prevSpace = true;
                }
                else
                {
                    prevSpace = false;
                }
            }
        }

        if (!needsNormalize)
        {
            return value;
        }

        var trimmed = span.Trim();
        var sb = new StringBuilder(trimmed.Length);
        var previousWasSpace = false;

        foreach (var ch in trimmed)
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

    public static string ComputeContentHash(string title, string tags, string bodyMd)
    {
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var buffer = ArrayPool<byte>.Shared.Rent(4096);
        ReadOnlySpan<byte> sep = [0];
        try
        {
            AppendUtf8(hasher, title, buffer);
            hasher.AppendData(sep);
            AppendUtf8(hasher, tags, buffer);
            hasher.AppendData(sep);
            AppendUtf8(hasher, bodyMd, buffer);

            Span<byte> hash = stackalloc byte[32];
            hasher.GetHashAndReset(hash);
            return Convert.ToHexStringLower(hash);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static void AppendUtf8(IncrementalHash hasher, string text, byte[] buffer)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        const int maxCharsPerChunk = 1024;
        var offset = 0;
        while (offset < text.Length)
        {
            var count = Math.Min(maxCharsPerChunk, text.Length - offset);
            // Avoid splitting a UTF-16 surrogate pair across chunks.
            if (offset + count < text.Length && char.IsHighSurrogate(text[offset + count - 1]))
            {
                count--;
            }

            var bytesWritten = Encoding.UTF8.GetBytes(text.AsSpan(offset, count), buffer);
            hasher.AppendData(buffer.AsSpan(0, bytesWritten));
            offset += count;
        }
    }

    public static string? TruncateWithBanner(string? text, int maxChars)
        => text is null || text.Length <= maxChars
            ? text
            : string.Concat(text.AsSpan(0, maxChars), $"\n\n...[truncated: exceeded {maxChars:N0} chars]");

    public static DateTimeOffset ParseUtcIso(string? raw)
        => DateTimeOffset.TryParse(
            raw,
            CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var dto)
            ? dto
            : DateTimeOffset.UtcNow;

    public static (IReadOnlyList<string> Headings, IReadOnlyList<string> WikiLinks) ExtractHeadingsAndWikiLinks(
        string? markdown,
        int maxLinks = 20)
        => ScanHeadingsAndWikiLinks(markdown, collectHeadings: true, collectLinks: true, maxLinks);

    private static (IReadOnlyList<string> Headings, IReadOnlyList<string> WikiLinks) ScanHeadingsAndWikiLinks(
        string? markdown,
        bool collectHeadings,
        bool collectLinks,
        int maxLinks)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return ([], []);
        }

        List<string>? headings = collectHeadings ? [] : null;
        List<string>? links = collectLinks && maxLinks > 0 ? [] : null;
        HashSet<string>? seenLinks = null;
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

            if (headings is not null && TryParseHeading(trimmed, out var level, out var headingText) && level >= 2)
            {
                headings.Add(headingText.ToString());
            }

            if (links is not null && links.Count < maxLinks && rawLine.IndexOf("[[".AsSpan(), StringComparison.Ordinal) >= 0)
            {
                var span = rawLine;
                while (!span.IsEmpty && links.Count < maxLinks)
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
                        seenLinks ??= new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                        var value = target.ToString();
                        if (seenLinks.Add(value))
                        {
                            links.Add(value);
                        }
                    }

                    span = span[(close + 2)..];
                }

                if (!collectHeadings && links.Count >= maxLinks)
                {
                    break;
                }
            }
        }

        return (headings ?? (IReadOnlyList<string>)[], links ?? (IReadOnlyList<string>)[]);
    }

    public static string? SliceLines(string? text, int fromLine, int lineCount)
    {
        if (string.IsNullOrEmpty(text) || lineCount <= 0)
        {
            return null;
        }

        long startLine = Math.Max(1, fromLine);
        long endLine = startLine + Math.Max(1, lineCount) - 1L;
        var sb = new StringBuilder();
        long lineNum = 0;
        var captured = 0;

        foreach (var rawLine in text.AsSpan().EnumerateLines())
        {
            lineNum++;
            if (lineNum >= startLine && lineNum <= endLine)
            {
                if (captured > 0)
                {
                    sb.Append('\n');
                }

                sb.Append(rawLine);
                captured++;
            }
        }

        if (captured == 0)
        {
            return null;
        }

        if (startLine > 1 || endLine < lineNum)
        {
            var actualEnd = Math.Min(endLine, lineNum);
            sb.Append($"\n\n...[lines {startLine}-{actualEnd} of {lineNum}]");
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
        => ScanHeadingsAndWikiLinks(markdown, collectHeadings: false, collectLinks: true, maxCount).WikiLinks;

    public static IReadOnlyList<string> ExtractHeadings(string? markdown)
        => ScanHeadingsAndWikiLinks(markdown, collectHeadings: true, collectLinks: false, maxLinks: 0).Headings;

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

        // Single-pass scan capturing exact match (priority) and first partial match fallback simultaneously.
        StringBuilder? exactSb = null;
        var exactOpen = false;
        var exactLevel = 0;

        StringBuilder? partialSb = null;
        var partialOpen = false;
        var partialLevel = 0;

        var inCodeFence = false;
        foreach (var rawLine in markdown.AsSpan().EnumerateLines())
        {
            var trimmed = rawLine.Trim();
            if (IsCodeFence(trimmed))
            {
                inCodeFence = !inCodeFence;
                if (exactOpen)
                {
                    exactSb!.Append(rawLine).Append('\n');
                }

                if (partialOpen)
                {
                    partialSb!.Append(rawLine).Append('\n');
                }

                continue;
            }

            if (!inCodeFence && TryParseHeading(trimmed, out var level, out var headingText))
            {
                if (exactOpen && level <= exactLevel)
                {
                    exactOpen = false;
                    break; // Exact match fully captured.
                }

                if (partialOpen && level <= partialLevel)
                {
                    partialOpen = false;
                }

                if (exactSb is null && MatchesHeading(headingText, query, exactMatch: true))
                {
                    exactSb = new StringBuilder();
                    exactOpen = true;
                    exactLevel = level;
                }

                if (partialSb is null && exactSb is null && MatchesHeading(headingText, query, exactMatch: false))
                {
                    partialSb = new StringBuilder();
                    partialOpen = true;
                    partialLevel = level;
                }
            }

            if (exactOpen)
            {
                exactSb!.Append(rawLine).Append('\n');
            }

            if (partialOpen)
            {
                partialSb!.Append(rawLine).Append('\n');
            }
        }

        if (exactSb is not null)
        {
            return exactSb.ToString().TrimEnd();
        }

        return partialSb?.ToString().TrimEnd();
    }

    public static string? ExtractQuerySnippets(string? markdown, string query, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(markdown) || string.IsNullOrWhiteSpace(query) || maxChars <= 0)
        {
            return null;
        }

        var collapsedQuery = CollapseWhitespace(query);
        var terms = TokenizeQueryTerms(collapsedQuery);
        if (terms.Length == 0)
        {
            return null;
        }

        var blocks = SplitHeadingAwareBlocks(markdown);
        if (blocks.Count == 0)
        {
            return null;
        }

        var scored = new List<(int Index, int Score, int HeadingLevel, string? Heading, string Text)>();
        for (var i = 0; i < blocks.Count; i++)
        {
            var (headingLevel, heading, blockText) = blocks[i];
            var distinctHits = 0;
            var totalHits = 0;
            var headingMatched = false;

            foreach (var term in terms)
            {
                var bodyHits = CountOccurrencesIgnoreCase(blockText, term);
                var headHits = heading is not null ? CountOccurrencesIgnoreCase(heading, term) : 0;
                if (headHits > 0)
                {
                    headingMatched = true;
                }

                if (bodyHits + headHits > 0)
                {
                    distinctHits++;
                    totalHits += bodyHits + headHits;
                }
            }

            if (distinctHits > 0)
            {
                var score = distinctHits * 10 + totalHits * 2 + (headingMatched ? 5 : 0);
                scored.Add((i, score, headingLevel, heading, blockText));
            }
        }

        if (scored.Count == 0)
        {
            return null;
        }

        scored.Sort(static (a, b) =>
        {
            var byScore = b.Score.CompareTo(a.Score);
            return byScore != 0 ? byScore : a.Index.CompareTo(b.Index);
        });

        var budget = Math.Max(200, maxChars - 140);
        var selected = new List<(int Index, int HeadingLevel, string? Heading, string Text)>();
        var usedChars = 0;

        foreach (var item in scored)
        {
            var blockCost = item.Text.Length + (item.Heading is not null ? item.Heading.Length + 6 : 0) + 4;
            if (selected.Count > 0 && usedChars + blockCost > budget)
            {
                continue;
            }

            selected.Add((item.Index, item.HeadingLevel, item.Heading, item.Text));
            usedChars += blockCost;
            if (usedChars >= budget)
            {
                break;
            }
        }

        selected.Sort(static (a, b) => a.Index.CompareTo(b.Index));

        var sb = new StringBuilder(Math.Min(markdown.Length, maxChars));
        string? lastHeading = null;
        for (var i = 0; i < selected.Count; i++)
        {
            var (_, headingLevel, heading, text) = selected[i];
            if (i > 0)
            {
                sb.Append("\n\n");
            }

            if (heading is not null
                && !string.Equals(heading, lastHeading, StringComparison.OrdinalIgnoreCase)
                && !text.StartsWith('#'))
            {
                sb.Append('#', Math.Clamp(headingLevel, 1, 6)).Append(' ').Append(heading).Append("\n\n");
                lastHeading = heading;
            }

            sb.Append(text);
        }

        sb.Append($"\n\n...[extracted {selected.Count} matching excerpts from {markdown.Length:N0} chars for query '{collapsedQuery}']");
        var result = sb.ToString();
        return result.Length <= maxChars ? result : result[..maxChars];
    }

    private static string[] TokenizeQueryTerms(string query)
    {
        var terms = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var sb = new StringBuilder();

        foreach (var ch in query)
        {
            if (char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' or '#' or '+')
            {
                sb.Append(char.ToLowerInvariant(ch));
            }
            else if (sb.Length > 0)
            {
                FlushToken(sb, terms, seen);
            }
        }

        if (sb.Length > 0)
        {
            FlushToken(sb, terms, seen);
        }

        return [.. terms];
    }

    private static void FlushToken(StringBuilder sb, List<string> terms, HashSet<string> seen)
    {
        var tok = sb.ToString().Trim('.', '-');
        sb.Clear();
        if ((tok.Length >= 2 || (tok.Length == 1 && tok[0] >= '\uAC00')) && seen.Add(tok))
        {
            terms.Add(tok);
        }
    }

    private static List<(int HeadingLevel, string? Heading, string Text)> SplitHeadingAwareBlocks(string markdown)
    {
        var blocks = new List<(int HeadingLevel, string? Heading, string Text)>();
        var current = new StringBuilder();
        var activeLevel = 2;
        string? activeHeading = null;
        var inCodeFence = false;

        foreach (var rawLine in markdown.AsSpan().EnumerateLines())
        {
            var trimmed = rawLine.Trim();
            if (IsCodeFence(trimmed))
            {
                inCodeFence = !inCodeFence;
                if (current.Length > 0)
                {
                    current.Append('\n');
                }

                current.Append(rawLine);
                continue;
            }

            if (!inCodeFence && TryParseHeading(trimmed, out var level, out var headingText))
            {
                if (current.Length > 0)
                {
                    blocks.Add((activeLevel, activeHeading, current.ToString().Trim()));
                    current.Clear();
                }

                activeLevel = level;
                activeHeading = headingText.ToString();
                continue;
            }

            if (!inCodeFence && trimmed.IsEmpty)
            {
                if (current.Length > 0)
                {
                    blocks.Add((activeLevel, activeHeading, current.ToString().Trim()));
                    current.Clear();
                }

                continue;
            }

            if (current.Length > 0)
            {
                current.Append('\n');
            }

            current.Append(rawLine);
        }

        if (current.Length > 0)
        {
            blocks.Add((activeLevel, activeHeading, current.ToString().Trim()));
        }

        return blocks;
    }

    private static int CountOccurrencesIgnoreCase(string text, string term)
    {
        var count = 0;
        var idx = 0;
        while ((idx = text.IndexOf(term, idx, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            count++;
            idx += term.Length;
        }

        return count;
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

        var content = trimmed[(level + 1)..].Trim();
        // CommonMark ATX closing sequence: strip trailing '#' ONLY when preceded by whitespace (preserves "## C#", "## F#").
        var end = content.Length;
        while (end > 0 && content[end - 1] == '#')
        {
            end--;
        }

        if (end < content.Length && (end == 0 || char.IsWhiteSpace(content[end - 1])))
        {
            content = content[..end].TrimEnd();
        }

        text = content;
        return !text.IsEmpty;
    }

    private static bool MatchesHeading(ReadOnlySpan<char> headingText, string query, bool exactMatch)
        => exactMatch
            ? headingText.Equals(query.AsSpan(), StringComparison.OrdinalIgnoreCase)
            : headingText.Contains(query.AsSpan(), StringComparison.OrdinalIgnoreCase);
}
