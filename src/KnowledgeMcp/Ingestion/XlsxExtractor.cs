using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;

namespace KnowledgeMcp.Ingestion;

internal static partial class XlsxExtractor
{
    public const int MaxSheets = 30;
    public const int MaxRowsPerSheet = 500;
    public const int MaxColsPerSheet = 50;

    public static string ExtractToMarkdown(string filePath)
    {
        using var archive = SafeArchiveReader.OpenSafeZip(filePath);
        long totalRead = 0;

        var sharedStrings = ReadSharedStrings(archive, ref totalRead);
        var dateStyleIndexes = ReadDateStyleIndexes(archive, ref totalRead);
        var (sheets, useDate1904) = ReadWorkbookSheets(archive, ref totalRead);

        if (sheets.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder();
        var processedSheets = 0;
        var truncatedSheets = false;

        foreach (var (sheetName, targetPath) in sheets)
        {
            if (processedSheets >= MaxSheets)
            {
                truncatedSheets = true;
                break;
            }

            var entry = SafeArchiveReader.FindEntryIgnoreCase(archive, targetPath);
            if (entry is null)
            {
                continue;
            }

            var sheetBytes = SafeArchiveReader.ReadEntryBytesSafe(entry, ref totalRead);
            var (rows, totalRowCount, colsTruncated) = ParseWorksheetRows(sheetBytes, sharedStrings, dateStyleIndexes, useDate1904);
            if (rows.Count == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append("\n\n");
            }

            sb.Append("## Sheet: ").Append(SanitizeHeading(sheetName)).Append("\n\n");
            sb.Append(SafeArchiveReader.FormatMarkdownTable(rows, MaxColsPerSheet));

            if (totalRowCount > rows.Count || colsTruncated)
            {
                sb.Append("\n\n_[truncated: showing ")
                    .Append(rows.Count)
                    .Append(" of ")
                    .Append(totalRowCount)
                    .Append(" non-empty rows");
                if (colsTruncated)
                {
                    sb.Append(", max ").Append(MaxColsPerSheet).Append(" columns");
                }

                sb.Append("]_");
            }

            processedSheets++;
        }

        if (truncatedSheets)
        {
            sb.Append($"\n\n_[truncated: showing first {MaxSheets} of {sheets.Count} sheets]_");
        }

        return sb.ToString().TrimEnd();
    }

    private static List<string> ReadSharedStrings(ZipArchive archive, ref long totalRead)
    {
        var list = new List<string>();
        var entry = SafeArchiveReader.FindEntryIgnoreCase(archive, "xl/sharedStrings.xml");
        if (entry is null)
        {
            return list;
        }

        var bytes = SafeArchiveReader.ReadEntryBytesSafe(entry, ref totalRead);
        using var ms = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(ms, SafeArchiveReader.CreateSafeXmlReaderSettings());

        StringBuilder? current = null;
        var inPhoneticRun = false;
        var inTextElement = false;

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                var local = reader.LocalName;
                if (local == "si")
                {
                    current = new StringBuilder();
                    if (reader.IsEmptyElement)
                    {
                        list.Add(string.Empty);
                        current = null;
                    }
                }
                else if (local == "rPh")
                {
                    if (!reader.IsEmptyElement)
                    {
                        inPhoneticRun = true;
                    }
                }
                else if (local == "t" && current is not null && !inPhoneticRun && !reader.IsEmptyElement)
                {
                    inTextElement = true;
                }
            }
            else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace)
            {
                if (inTextElement && current is not null)
                {
                    current.Append(reader.Value);
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                if (reader.LocalName == "t")
                {
                    inTextElement = false;
                }
                else if (reader.LocalName == "rPh")
                {
                    inPhoneticRun = false;
                }
                else if (reader.LocalName == "si" && current is not null)
                {
                    list.Add(current.ToString());
                    current = null;
                    inTextElement = false;
                }
            }
        }

        return list;
    }

    private static HashSet<int> ReadDateStyleIndexes(ZipArchive archive, ref long totalRead)
    {
        var dateStyleIndices = new HashSet<int>();
        var entry = SafeArchiveReader.FindEntryIgnoreCase(archive, "xl/styles.xml");
        if (entry is null)
        {
            return dateStyleIndices;
        }

        var bytes = SafeArchiveReader.ReadEntryBytesSafe(entry, ref totalRead);
        using var ms = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(ms, SafeArchiveReader.CreateSafeXmlReaderSettings());

        var customDateFmtIds = new HashSet<int>();
        var inCellXfs = false;
        var xfIndex = 0;

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                if (reader.LocalName == "numFmt")
                {
                    var idRaw = reader.GetAttribute("numFmtId");
                    var code = reader.GetAttribute("formatCode");
                    if (int.TryParse(idRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fmtId)
                        && IsCustomDateFormatCode(code))
                    {
                        customDateFmtIds.Add(fmtId);
                    }
                }
                else if (reader.LocalName == "cellXfs")
                {
                    inCellXfs = !reader.IsEmptyElement;
                }
                else if (inCellXfs && reader.LocalName == "xf")
                {
                    var fmtIdRaw = reader.GetAttribute("numFmtId");
                    if (int.TryParse(fmtIdRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var fmtId)
                        && (IsBuiltInDateFormatId(fmtId) || customDateFmtIds.Contains(fmtId)))
                    {
                        dateStyleIndices.Add(xfIndex);
                    }

                    xfIndex++;
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement && reader.LocalName == "cellXfs")
            {
                inCellXfs = false;
            }
        }

        return dateStyleIndices;
    }

    private static (List<(string Name, string Path)> Sheets, bool UseDate1904) ReadWorkbookSheets(
        ZipArchive archive,
        ref long totalRead)
    {
        var rels = ReadWorkbookRels(archive, ref totalRead);
        var sheets = new List<(string Name, string Path)>();
        var useDate1904 = false;

        var wbEntry = SafeArchiveReader.FindEntryIgnoreCase(archive, "xl/workbook.xml");
        if (wbEntry is not null)
        {
            var bytes = SafeArchiveReader.ReadEntryBytesSafe(wbEntry, ref totalRead);
            using var ms = new MemoryStream(bytes, writable: false);
            using var reader = XmlReader.Create(ms, SafeArchiveReader.CreateSafeXmlReaderSettings());

            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element)
                {
                    continue;
                }

                if (reader.LocalName == "workbookPr")
                {
                    var d1904 = reader.GetAttribute("date1904");
                    useDate1904 = string.Equals(d1904, "1", StringComparison.Ordinal)
                        || string.Equals(d1904, "true", StringComparison.OrdinalIgnoreCase);
                }
                else if (reader.LocalName == "sheet")
                {
                    var name = reader.GetAttribute("name") ?? $"Sheet{sheets.Count + 1}";
                    var relId = reader.GetAttribute("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships")
                        ?? reader.GetAttribute("r:id");

                    string? targetPath = null;
                    if (!string.IsNullOrEmpty(relId) && rels.TryGetValue(relId, out var resolved))
                    {
                        targetPath = resolved;
                    }
                    else
                    {
                        targetPath = $"xl/worksheets/sheet{sheets.Count + 1}.xml";
                    }

                    if (!string.IsNullOrEmpty(targetPath))
                    {
                        sheets.Add((name, targetPath));
                    }
                }
            }
        }

        if (sheets.Count == 0)
        {
            // Fallback: discover xl/worksheets/sheet*.xml sorted numerically
            var discovered = new List<(int Index, string Path)>();
            foreach (var entry in archive.Entries)
            {
                var p = entry.FullName.Replace('\\', '/').TrimStart('/');
                var match = SheetFileRegex().Match(p);
                if (match.Success && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx))
                {
                    discovered.Add((idx, p));
                }
            }

            discovered.Sort(static (a, b) => a.Index.CompareTo(b.Index));
            foreach (var (idx, path) in discovered)
            {
                sheets.Add(($"Sheet{idx}", path));
            }
        }

        return (sheets, useDate1904);
    }

    private static Dictionary<string, string> ReadWorkbookRels(ZipArchive archive, ref long totalRead)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        var entry = SafeArchiveReader.FindEntryIgnoreCase(archive, "xl/_rels/workbook.xml.rels");
        if (entry is null)
        {
            return map;
        }

        var bytes = SafeArchiveReader.ReadEntryBytesSafe(entry, ref totalRead);
        using var ms = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(ms, SafeArchiveReader.CreateSafeXmlReaderSettings());

        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Relationship")
            {
                continue;
            }

            var id = reader.GetAttribute("Id");
            var target = reader.GetAttribute("Target");
            var targetMode = reader.GetAttribute("TargetMode");
            if (string.IsNullOrWhiteSpace(id)
                || string.IsNullOrWhiteSpace(target)
                || string.Equals(targetMode, "External", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var resolved = SafeArchiveReader.ResolveSafeArchiveEntryPath("xl", target);
            if (resolved is not null)
            {
                map[id] = resolved;
            }
        }

        return map;
    }

    private static (List<IReadOnlyList<string>> Rows, int TotalNonEmptyRows, bool ColsTruncated) ParseWorksheetRows(
        byte[] sheetBytes,
        List<string> sharedStrings,
        HashSet<int> dateStyleIndexes,
        bool useDate1904)
    {
        var rows = new List<IReadOnlyList<string>>();
        var totalNonEmptyRows = 0;
        var colsTruncated = false;

        using var ms = new MemoryStream(sheetBytes, writable: false);
        using var reader = XmlReader.Create(ms, SafeArchiveReader.CreateSafeXmlReaderSettings());

        List<string>? currentRow = null;
        var currentColIndex = 0;
        string? cellType = null;
        var cellStyleIndex = -1;
        StringBuilder? cellValue = null;
        var inCell = false;
        var inValueElement = false;

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                var local = reader.LocalName;
                if (local == "row")
                {
                    currentRow = [];
                    currentColIndex = 0;
                    if (reader.IsEmptyElement)
                    {
                        currentRow = null;
                    }
                }
                else if (local == "c" && currentRow is not null)
                {
                    inCell = !reader.IsEmptyElement;
                    inValueElement = false;
                    cellType = reader.GetAttribute("t");
                    var styleRaw = reader.GetAttribute("s");
                    cellStyleIndex = int.TryParse(styleRaw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sIdx) ? sIdx : -1;
                    var cellRef = reader.GetAttribute("r");
                    var parsedCol = ParseColumnIndex(cellRef);
                    if (parsedCol >= 0)
                    {
                        currentColIndex = parsedCol;
                    }

                    cellValue = new StringBuilder();
                    if (!inCell)
                    {
                        currentColIndex++;
                    }
                }
                else if (inCell && cellValue is not null && (local == "v" || local == "t") && !reader.IsEmptyElement)
                {
                    inValueElement = true;
                }
            }
            else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace)
            {
                if (inValueElement && cellValue is not null)
                {
                    cellValue.Append(reader.Value);
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                var local = reader.LocalName;
                if (local is "v" or "t")
                {
                    inValueElement = false;
                }
                else if (local == "c" && currentRow is not null)
                {
                    var text = FormatCellValue(cellType, cellStyleIndex, cellValue?.ToString() ?? string.Empty, sharedStrings, dateStyleIndexes, useDate1904);
                    if (currentColIndex >= MaxColsPerSheet)
                    {
                        if (!string.IsNullOrWhiteSpace(text))
                        {
                            colsTruncated = true;
                        }
                    }
                    else
                    {
                        while (currentRow.Count <= currentColIndex)
                        {
                            currentRow.Add(string.Empty);
                        }

                        currentRow[currentColIndex] = text;
                    }

                    currentColIndex++;
                    inCell = false;
                    inValueElement = false;
                    cellValue = null;
                }
                else if (local == "row" && currentRow is not null)
                {
                    if (RowHasContent(currentRow))
                    {
                        totalNonEmptyRows++;
                        if (rows.Count < MaxRowsPerSheet)
                        {
                            rows.Add(currentRow);
                        }
                    }

                    currentRow = null;
                }
            }
        }

        return (rows, totalNonEmptyRows, colsTruncated);
    }

    private static string FormatCellValue(
        string? cellType,
        int styleIndex,
        string raw,
        List<string> sharedStrings,
        HashSet<int> dateStyleIndexes,
        bool useDate1904)
    {
        if (string.IsNullOrEmpty(raw))
        {
            return string.Empty;
        }

        if (string.Equals(cellType, "s", StringComparison.Ordinal))
        {
            return int.TryParse(raw.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var idx)
                && idx >= 0 && idx < sharedStrings.Count
                ? sharedStrings[idx]
                : string.Empty;
        }

        if (string.Equals(cellType, "b", StringComparison.Ordinal))
        {
            return raw.Trim() == "1" ? "TRUE" : "FALSE";
        }

        if (string.Equals(cellType, "inlineStr", StringComparison.Ordinal)
            || string.Equals(cellType, "str", StringComparison.Ordinal)
            || string.Equals(cellType, "e", StringComparison.Ordinal))
        {
            return raw;
        }

        // Numeric (default) — check Excel date serial format
        if (styleIndex >= 0
            && dateStyleIndexes.Contains(styleIndex)
            && double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var serial)
            && serial is >= 1.0 and < 2_958_466.0)
        {
            var epoch = useDate1904 ? new DateTime(1904, 1, 1) : new DateTime(1899, 12, 30);
            var dt = epoch.AddDays(serial);
            var hasTime = Math.Abs(serial - Math.Truncate(serial)) > 0.0001;
            return hasTime
                ? dt.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture)
                : dt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        }

        return raw.Trim();
    }

    internal static int ParseColumnIndex(string? cellRef)
    {
        if (string.IsNullOrWhiteSpace(cellRef))
        {
            return -1;
        }

        var index = 0;
        var foundLetter = false;
        foreach (var ch in cellRef)
        {
            if (ch is >= 'A' and <= 'Z')
            {
                index = index * 26 + (ch - 'A' + 1);
                foundLetter = true;
            }
            else if (ch is >= 'a' and <= 'z')
            {
                index = index * 26 + (ch - 'a' + 1);
                foundLetter = true;
            }
            else
            {
                break;
            }
        }

        return foundLetter ? index - 1 : -1;
    }

    private static bool RowHasContent(List<string> row)
    {
        for (var i = 0; i < row.Count; i++)
        {
            if (!string.IsNullOrWhiteSpace(row[i]))
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsBuiltInDateFormatId(int id)
        => id is (>= 14 and <= 22) or (>= 27 and <= 36) or (>= 45 and <= 47) or (>= 50 and <= 58);

    private static bool IsCustomDateFormatCode(string? code)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            return false;
        }

        // Remove quoted literals and bracketed color/locale tokens before checking date tokens
        var cleaned = BracketOrQuoteRegex().Replace(code, string.Empty);
        if (cleaned.Contains('#') || cleaned.Contains('0') || cleaned.Contains('$') || cleaned.Contains('€') || cleaned.Contains('₩'))
        {
            return false;
        }

        return cleaned.Contains('y', StringComparison.OrdinalIgnoreCase)
            && (cleaned.Contains('m', StringComparison.OrdinalIgnoreCase) || cleaned.Contains('d', StringComparison.OrdinalIgnoreCase));
    }

    private static string SanitizeHeading(string name)
        => string.IsNullOrWhiteSpace(name) ? "Sheet" : name.Replace('\r', ' ').Replace('\n', ' ').Trim();

    [GeneratedRegex(@"^xl/worksheets/sheet(\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SheetFileRegex();

    [GeneratedRegex(@"""[^""]*""|\[[^\]]*\]", RegexOptions.CultureInvariant)]
    private static partial Regex BracketOrQuoteRegex();
}
