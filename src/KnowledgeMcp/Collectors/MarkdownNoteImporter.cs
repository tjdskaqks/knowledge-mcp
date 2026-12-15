using System.Text;
using KnowledgeMcp.Security;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Collectors;

public static class MarkdownNoteImporter
{
    private static readonly char[] BracketChars = ['[', ']'];

    public static async Task<IReadOnlyList<KnowledgeDocument>> ImportDirectoryAsync(
        string directoryPath,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            throw new DirectoryNotFoundException($"Notes directory not found: {directoryPath}");
        }

        var rootFull = Path.GetFullPath(directoryPath);
        var files = Directory.EnumerateFiles(rootFull, "*.md", SearchOption.AllDirectories)
            .OrderBy(static f => f, StringComparer.OrdinalIgnoreCase)
            .ToArray();

        var now = DateTimeOffset.UtcNow;
        var results = new List<KnowledgeDocument>(files.Length);

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();

            var rawContent = await File.ReadAllTextAsync(file, Encoding.UTF8, ct);
            var relative = Path.GetRelativePath(rootFull, file);
            var stripped = ContentSecurityGuard.StripPrivateAndContextTags(rawContent);
            var (content, redactedLabels) = ContentSecurityGuard.RedactSecrets(stripped);
            if (redactedLabels.Count > 0)
            {
                Console.Error.WriteLine($"[Import Notes][Security] Redacted {string.Join(", ", redactedLabels)} in '{relative}'.");
            }

            var relativeWithoutExt = Path.ChangeExtension(relative, null);
            var id = $"note:{TextFormatting.Slugify(relativeWithoutExt)}";

            var (frontmatterTags, title) = ParseMetadata(content, Path.GetFileNameWithoutExtension(file));
            var summary = TextFormatting.ExtractSummaryFromMarkdown(content, title);
            var publishedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);

            results.Add(new KnowledgeDocument(
                Id: id,
                Kind: "note",
                Title: title,
                SourceUrl: new Uri(file).AbsoluteUri,
                PublishedAt: publishedAt,
                OneLineSummary: summary,
                Tags: string.IsNullOrWhiteSpace(frontmatterTags) ? "note,adr" : frontmatterTags,
                BodyMd: content.TrimEnd(),
                CollectedAt: now));
        }

        return results;
    }

    private static (string? Tags, string Title) ParseMetadata(string markdown, string fallbackTitle)
    {
        string? tags = null;
        string? title = null;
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
                    continue;
                }

                if (line.StartsWith("tags:".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    var raw = line[5..].Trim().Trim(BracketChars);
                    tags = TextFormatting.CollapseWhitespace(raw.ToString());
                }

                continue;
            }

            if (!line.StartsWith("# ".AsSpan(), StringComparison.Ordinal))
            {
                continue;
            }

            title = TextFormatting.CollapseWhitespace(line[2..].ToString());
            break;
        }

        return (tags, string.IsNullOrWhiteSpace(title) ? fallbackTitle : title);
    }
}
