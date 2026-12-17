using System.IO.Compression;
using System.Text;
using System.Xml;

namespace KnowledgeMcp.Ingestion;

internal static class SafeArchiveReader
{
    public const long DefaultMaxArchiveBytes = 50L * 1024 * 1024;
    public const long DefaultMaxEntryUncompressedBytes = 20L * 1024 * 1024;
    public const long DefaultMaxTotalUncompressedBytes = 50L * 1024 * 1024;
    public const int DefaultMaxEntries = 1000;

    public static XmlReaderSettings CreateSafeXmlReaderSettings(long maxCharactersInDocument = 20_000_000)
        => new()
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = maxCharactersInDocument,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            CheckCharacters = false
        };

    public static ZipArchive OpenSafeZip(
        string filePath,
        long maxArchiveBytes = DefaultMaxArchiveBytes,
        int maxEntries = DefaultMaxEntries)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists)
        {
            throw new FileNotFoundException($"Archive not found: {filePath}", filePath);
        }

        if (info.Length > maxArchiveBytes)
        {
            throw new InvalidDataException(
                $"Archive exceeds maximum allowed size of {maxArchiveBytes / (1024 * 1024)} MB.");
        }

        var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        try
        {
            var archive = new ZipArchive(stream, ZipArchiveMode.Read, leaveOpen: false);
            if (archive.Entries.Count > maxEntries)
            {
                archive.Dispose();
                throw new InvalidDataException(
                    $"Archive exceeds maximum allowed entry count ({maxEntries}).");
            }

            return archive;
        }
        catch
        {
            stream.Dispose();
            throw;
        }
    }

    public static byte[] ReadEntryBytesSafe(
        ZipArchiveEntry entry,
        ref long totalRead,
        long maxEntryBytes = DefaultMaxEntryUncompressedBytes,
        long maxTotalBytes = DefaultMaxTotalUncompressedBytes)
    {
        if (entry.Length > maxEntryBytes)
        {
            throw new InvalidDataException(
                $"Archive entry '{entry.FullName}' exceeds maximum allowed uncompressed size ({maxEntryBytes:N0} bytes).");
        }

        if (totalRead + Math.Max(0L, entry.Length) > maxTotalBytes)
        {
            throw new InvalidDataException(
                $"Archive total uncompressed size exceeds maximum allowed budget ({maxTotalBytes:N0} bytes).");
        }

        using var source = entry.Open();
        using var output = new MemoryStream(entry.Length is > 0 and <= 1024 * 1024 ? (int)entry.Length : 4096);
        var buffer = new byte[8192];
        long entryRead = 0;

        int bytesRead;
        while ((bytesRead = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            entryRead += bytesRead;
            totalRead += bytesRead;

            if (entryRead > maxEntryBytes)
            {
                throw new InvalidDataException(
                    $"Archive entry '{entry.FullName}' exceeded maximum uncompressed size while reading (potential ZIP bomb).");
            }

            if (totalRead > maxTotalBytes)
            {
                throw new InvalidDataException(
                    "Archive exceeded total uncompressed budget while reading (potential ZIP bomb).");
            }

            output.Write(buffer, 0, bytesRead);
        }

        return output.ToArray();
    }

    public static ZipArchiveEntry? FindEntryIgnoreCase(ZipArchive archive, string normalizedPath)
    {
        var exact = archive.GetEntry(normalizedPath);
        if (exact is not null)
        {
            return exact;
        }

        foreach (var entry in archive.Entries)
        {
            var entryPath = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (string.Equals(entryPath, normalizedPath, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    public static string? ResolveSafeArchiveEntryPath(string baseDir, string relativeTarget)
    {
        if (string.IsNullOrWhiteSpace(relativeTarget))
        {
            return null;
        }

        var normalized = relativeTarget.Trim().Replace('\\', '/');
        if (normalized.Contains(':', StringComparison.Ordinal))
        {
            return null;
        }

        var segments = new List<string>();
        if (!normalized.StartsWith('/'))
        {
            foreach (var part in baseDir.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries))
            {
                if (part == ".")
                {
                    continue;
                }

                if (part == "..")
                {
                    if (segments.Count == 0)
                    {
                        return null;
                    }

                    segments.RemoveAt(segments.Count - 1);
                }
                else
                {
                    segments.Add(part);
                }
            }
        }

        foreach (var part in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                if (segments.Count == 0)
                {
                    return null;
                }

                segments.RemoveAt(segments.Count - 1);
            }
            else
            {
                segments.Add(part);
            }
        }

        return segments.Count == 0 ? null : string.Join('/', segments);
    }

    public static string FormatMarkdownTable(
        IReadOnlyList<IReadOnlyList<string>> rows,
        int maxCols = 50,
        int maxCellChars = 200)
    {
        if (rows.Count == 0)
        {
            return string.Empty;
        }

        var colCount = 0;
        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            for (var c = Math.Min(row.Count, maxCols) - 1; c >= 0; c--)
            {
                if (!string.IsNullOrWhiteSpace(row[c]))
                {
                    if (c + 1 > colCount)
                    {
                        colCount = c + 1;
                    }

                    break;
                }
            }
        }

        if (colCount == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        AppendTableRow(sb, rows[0], colCount, maxCellChars, isHeader: true);

        sb.Append('|');
        for (var c = 0; c < colCount; c++)
        {
            sb.Append(" --- |");
        }

        sb.Append('\n');

        for (var r = 1; r < rows.Count; r++)
        {
            AppendTableRow(sb, rows[r], colCount, maxCellChars, isHeader: false);
        }

        return sb.ToString().TrimEnd();
    }

    private static void AppendTableRow(
        StringBuilder sb,
        IReadOnlyList<string> row,
        int colCount,
        int maxCellChars,
        bool isHeader)
    {
        sb.Append('|');
        for (var c = 0; c < colCount; c++)
        {
            var raw = c < row.Count ? row[c] : string.Empty;
            var cell = SanitizeCell(raw, maxCellChars);
            if (isHeader && string.IsNullOrEmpty(cell))
            {
                cell = $"Col {c + 1}";
            }

            sb.Append(' ').Append(cell).Append(" |");
        }

        sb.Append('\n');
    }

    internal static string SanitizeCell(string? raw, int maxCellChars = 200)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(Math.Min(raw.Length, maxCellChars + 8));
        var prevSpace = false;
        foreach (var ch in raw.AsSpan().Trim())
        {
            if (ch is '\r' or '\n' or '\t' || char.IsWhiteSpace(ch))
            {
                if (!prevSpace)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
            }
            else if (ch == '|')
            {
                sb.Append("\\|");
                prevSpace = false;
            }
            else
            {
                sb.Append(ch);
                prevSpace = false;
            }

            if (sb.Length >= maxCellChars)
            {
                break;
            }
        }

        var result = sb.ToString().Trim();
        if (raw.Trim().Length > maxCellChars && result.Length >= maxCellChars && maxCellChars > 3)
        {
            return string.Concat(result.AsSpan(0, maxCellChars - 3).TrimEnd(), "...");
        }

        return result;
    }
}
