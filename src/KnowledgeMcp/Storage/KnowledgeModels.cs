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
    string Tags);

public static class TextFormatting
{
    public const int MaxSummaryLength = 120;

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
        if (!string.IsNullOrWhiteSpace(markdown))
        {
            var inFrontmatter = false;
            var lines = markdown.Split('\n');
            for (var i = 0; i < lines.Length; i++)
            {
                var line = lines[i].Trim();
                if (i == 0 && line == "---")
                {
                    inFrontmatter = true;
                    continue;
                }

                if (inFrontmatter)
                {
                    if (line == "---")
                    {
                        inFrontmatter = false;
                    }
                    continue;
                }

                if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#') || line.StartsWith("```", StringComparison.Ordinal))
                {
                    continue;
                }

                var cleaned = line.TrimStart('>', '-', '*', ' ');
                if (!string.IsNullOrWhiteSpace(cleaned))
                {
                    return NormalizeSummary(cleaned, fallback, maxLength);
                }
            }
        }

        return NormalizeSummary(fallback, fallback, maxLength);
    }

    public static string Slugify(string input, int maxLength = 64)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return ComputeShortHash(Guid.NewGuid().ToString("N"));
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
                if (!previousWasSpace)
                {
                    sb.Append(' ');
                    previousWasSpace = true;
                }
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
        return Convert.ToHexString(hash.AsSpan(0, 6)).ToLowerInvariant();
    }
}
