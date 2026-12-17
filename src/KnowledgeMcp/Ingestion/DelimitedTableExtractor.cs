using System.Text;

namespace KnowledgeMcp.Ingestion;

internal static class DelimitedTableExtractor
{
    public const long MaxFileBytes = 20L * 1024 * 1024;
    public const int MaxRows = 500;
    public const int MaxCols = 50;

    public static async Task<string> ExtractToMarkdownAsync(
        string filePath,
        char delimiter,
        CancellationToken ct = default)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists)
        {
            throw new FileNotFoundException($"Table file not found: {filePath}", filePath);
        }

        if (info.Length > MaxFileBytes)
        {
            throw new InvalidDataException($"Table file exceeds maximum allowed size of {MaxFileBytes / (1024 * 1024)} MB.");
        }

        var content = await File.ReadAllTextAsync(filePath, Encoding.UTF8, ct);
        return ParseToMarkdown(content, delimiter);
    }

    public static string ParseToMarkdown(string content, char delimiter)
    {
        if (string.IsNullOrWhiteSpace(content))
        {
            return string.Empty;
        }

        var text = content.Length > 0 && content[0] == '\uFEFF' ? content[1..] : content;
        var rows = new List<IReadOnlyList<string>>();
        var totalNonEmptyRows = 0;
        var colsTruncated = false;

        var currentRow = new List<string>();
        var field = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < text.Length; i++)
        {
            var ch = text[i];
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (i + 1 < text.Length && text[i + 1] == '"')
                    {
                        field.Append('"');
                        i++;
                    }
                    else
                    {
                        inQuotes = false;
                    }
                }
                else
                {
                    field.Append(ch);
                }

                continue;
            }

            if (ch == '"' && field.Length == 0)
            {
                inQuotes = true;
            }
            else if (ch == delimiter)
            {
                AppendField(currentRow, field, ref colsTruncated);
            }
            else if (ch == '\r' || ch == '\n')
            {
                if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                AppendField(currentRow, field, ref colsTruncated);
                FlushRow(currentRow, rows, ref totalNonEmptyRows);
                currentRow = [];
            }
            else
            {
                field.Append(ch);
            }
        }

        if (field.Length > 0 || currentRow.Count > 0)
        {
            AppendField(currentRow, field, ref colsTruncated);
            FlushRow(currentRow, rows, ref totalNonEmptyRows);
        }

        if (rows.Count == 0)
        {
            return string.Empty;
        }

        var table = SafeArchiveReader.FormatMarkdownTable(rows, MaxCols);
        if (string.IsNullOrEmpty(table))
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        sb.Append("## Table Data\n\n");
        sb.Append(table);

        if (totalNonEmptyRows > rows.Count || colsTruncated)
        {
            sb.Append("\n\n_[truncated: showing ")
                .Append(rows.Count)
                .Append(" of ")
                .Append(totalNonEmptyRows)
                .Append(" non-empty rows");
            if (colsTruncated)
            {
                sb.Append(", max ").Append(MaxCols).Append(" columns");
            }

            sb.Append("]_");
        }

        return sb.ToString();
    }

    private static void AppendField(List<string> row, StringBuilder field, ref bool colsTruncated)
    {
        var value = field.ToString();
        field.Clear();
        if (row.Count < MaxCols)
        {
            row.Add(value);
        }
        else if (!string.IsNullOrWhiteSpace(value))
        {
            colsTruncated = true;
        }
    }

    private static void FlushRow(List<string> currentRow, List<IReadOnlyList<string>> rows, ref int totalNonEmptyRows)
    {
        var hasContent = false;
        for (var i = 0; i < currentRow.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(currentRow[i]))
            {
                hasContent = true;
                break;
            }
        }

        if (!hasContent)
        {
            return;
        }

        totalNonEmptyRows++;
        if (rows.Count < MaxRows)
        {
            rows.Add(currentRow);
        }
    }
}
