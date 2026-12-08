using System.Text;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Cli;

public sealed record ExportResult(int NotesExported, int MemoriesExported, string OutputDirectory);

public static class MarkdownExporter
{
    public static async Task<ExportResult> ExportAsync(
        KnowledgeRepository docsRepository,
        MemoryRepository memoryRepository,
        string outputDirectory,
        bool includeMemories = true,
        CancellationToken ct = default)
    {
        var fullOut = Path.GetFullPath(outputDirectory);
        var notesDir = Path.Combine(fullOut, "notes");
        Directory.CreateDirectory(notesDir);

        var notes = await docsRepository.GetAllNotesAsync(ct);
        var notesExported = 0;

        foreach (var note in notes)
        {
            var rawSlug = note.Id.StartsWith("note:", StringComparison.OrdinalIgnoreCase)
                ? note.Id["note:".Length..]
                : note.Id;
            var fileName = $"{SanitizeFileName(rawSlug)}.md";
            var filePath = Path.Combine(notesDir, fileName);

            var sb = new StringBuilder();
            sb.AppendLine("---");
            sb.AppendLine($"id: {note.Id}");
            sb.AppendLine($"title: {note.Title}");
            sb.AppendLine($"tags: {note.Tags}");
            sb.AppendLine($"published_at: {KnowledgeRepository.FormatUtc(note.PublishedAt)}");
            if (!string.IsNullOrWhiteSpace(note.SourceUrl))
            {
                sb.AppendLine($"source_url: {note.SourceUrl}");
            }

            sb.AppendLine("---");
            var body = StripLeadingFrontmatter(note.BodyMd).Trim();
            if (!body.StartsWith("# ", StringComparison.Ordinal))
            {
                sb.AppendLine($"# {note.Title}");
                sb.AppendLine();
            }

            sb.AppendLine(body);
            await File.WriteAllTextAsync(filePath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
            notesExported++;
        }

        var memoriesExported = 0;
        if (includeMemories)
        {
            var memories = await memoryRepository.GetAllActiveMemoriesAsync(ct);
            if (memories.Count > 0)
            {
                var memDir = Path.Combine(fullOut, "memories");
                Directory.CreateDirectory(memDir);

                foreach (var group in memories.GroupBy(static m => m.Project, StringComparer.OrdinalIgnoreCase))
                {
                    var projFile = Path.Combine(memDir, $"{SanitizeFileName(group.Key)}.md");
                    var sb = new StringBuilder();
                    sb.AppendLine("---");
                    sb.AppendLine($"project: {group.Key}");
                    sb.AppendLine("kind: agent_memories");
                    sb.AppendLine("---");
                    sb.AppendLine($"# Shared Memories — `{group.Key}`");
                    sb.AppendLine();

                    foreach (var catGroup in group.GroupBy(static m => m.Category, StringComparer.OrdinalIgnoreCase))
                    {
                        sb.AppendLine($"## {catGroup.Key}");
                        sb.AppendLine();
                        foreach (var item in catGroup)
                        {
                            var filesSuffix = string.IsNullOrWhiteSpace(item.RelatedFiles)
                                ? string.Empty
                                : $" _(files: `{item.RelatedFiles}`)_";
                            var ttlSuffix = string.IsNullOrWhiteSpace(item.ExpiresAt)
                                ? string.Empty
                                : $" _(expires: {item.ExpiresAt})_";
                            sb.AppendLine($"- `[{item.Id}]` {item.Fact}{filesSuffix}{ttlSuffix}");
                            memoriesExported++;
                        }

                        sb.AppendLine();
                    }

                    await File.WriteAllTextAsync(projFile, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), ct);
                }
            }
        }

        return new ExportResult(notesExported, memoriesExported, fullOut);
    }

    private static string StripLeadingFrontmatter(string markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown))
        {
            return string.Empty;
        }

        var trimmedStart = markdown.TrimStart();
        if (!trimmedStart.StartsWith("---", StringComparison.Ordinal))
        {
            return markdown;
        }

        var lines = markdown.Split('\n');
        if (lines.Length < 3 || lines[0].Trim() != "---")
        {
            return markdown;
        }

        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Trim() == "---")
            {
                return string.Join('\n', lines[(i + 1)..]);
            }
        }

        return markdown;
    }

    private static string SanitizeFileName(string value)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(value.Length);
        foreach (var ch in value)
        {
            sb.Append(Array.IndexOf(invalid, ch) >= 0 ? '-' : ch);
        }

        var cleaned = sb.ToString().Trim('.', '-', ' ');
        return string.IsNullOrEmpty(cleaned) ? "untitled" : cleaned;
    }
}
