using System.Text;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Collectors;

public sealed class MarkdownNoteImporter
{
    public async Task<IReadOnlyList<KnowledgeDocument>> ImportDirectoryAsync(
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

            var content = await File.ReadAllTextAsync(file, Encoding.UTF8, ct);
            var relative = Path.GetRelativePath(rootFull, file);
            var relativeWithoutExt = Path.ChangeExtension(relative, null) ?? Path.GetFileNameWithoutExtension(file);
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
                    continue;
                }

                if (line.StartsWith("tags:", StringComparison.OrdinalIgnoreCase))
                {
                    var raw = line[5..].Trim().Trim('[', ']');
                    tags = TextFormatting.CollapseWhitespace(raw);
                }

                continue;
            }

            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                title = TextFormatting.CollapseWhitespace(line[2..]);
                break;
            }
        }

        return (tags, string.IsNullOrWhiteSpace(title) ? fallbackTitle : title);
    }
}
