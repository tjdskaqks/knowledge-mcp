using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace KnowledgeMcp.Ingestion;

internal static partial class PptxExtractor
{
    public const int MaxSlides = 200;
    private static readonly XNamespace DrawingNs = "http://schemas.openxmlformats.org/drawingml/2006/main";

    public static string ExtractToMarkdown(string filePath)
    {
        using var archive = SafeArchiveReader.OpenSafeZip(filePath);
        long totalRead = 0;

        var slides = new List<(int Number, string Path, ZipArchiveEntry Entry)>();
        foreach (var entry in archive.Entries)
        {
            var normalized = entry.FullName.Replace('\\', '/').TrimStart('/');
            var match = SlideFileRegex().Match(normalized);
            if (match.Success
                && int.TryParse(match.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var num))
            {
                slides.Add((num, normalized, entry));
            }
        }

        if (slides.Count == 0)
        {
            return string.Empty;
        }

        slides.Sort(static (a, b) => a.Number.CompareTo(b.Number));

        var sb = new StringBuilder();
        var count = 0;
        foreach (var (slideNum, _, slideEntry) in slides)
        {
            if (count >= MaxSlides)
            {
                sb.Append($"\n\n_[truncated: showing first {MaxSlides} of {slides.Count} slides]_");
                break;
            }

            var slideBytes = SafeArchiveReader.ReadEntryBytesSafe(slideEntry, ref totalRead);
            var lines = ExtractDrawingParagraphs(slideBytes);
            var notesLines = ExtractSlideNotes(archive, slideNum, ref totalRead);

            if (lines.Count == 0 && notesLines.Count == 0)
            {
                continue;
            }

            if (sb.Length > 0)
            {
                sb.Append("\n\n");
            }

            var startIdx = 0;
            if (lines.Count > 0 && lines[0].Length <= 80)
            {
                sb.Append("## Slide ").Append(slideNum).Append(": ").Append(lines[0]);
                startIdx = 1;
            }
            else
            {
                sb.Append("## Slide ").Append(slideNum);
            }

            if (startIdx < lines.Count)
            {
                sb.Append("\n\n");
                for (var i = startIdx; i < lines.Count; i++)
                {
                    sb.Append("- ").Append(lines[i]).Append('\n');
                }
            }

            if (notesLines.Count > 0)
            {
                sb.Append("\n### Speaker Notes\n\n");
                foreach (var note in notesLines)
                {
                    sb.Append(note).Append('\n');
                }
            }

            count++;
        }

        return sb.ToString().TrimEnd();
    }

    private static List<string> ExtractSlideNotes(ZipArchive archive, int slideNum, ref long totalRead)
    {
        var relsPath = $"ppt/slides/_rels/slide{slideNum}.xml.rels";
        var relsEntry = SafeArchiveReader.FindEntryIgnoreCase(archive, relsPath);
        if (relsEntry is null)
        {
            return [];
        }

        var relsBytes = SafeArchiveReader.ReadEntryBytesSafe(relsEntry, ref totalRead);
        using var ms = new MemoryStream(relsBytes, writable: false);
        using var reader = XmlReader.Create(ms, SafeArchiveReader.CreateSafeXmlReaderSettings());

        string? notesPath = null;
        while (reader.Read())
        {
            if (reader.NodeType != XmlNodeType.Element || reader.LocalName != "Relationship")
            {
                continue;
            }

            var type = reader.GetAttribute("Type") ?? string.Empty;
            var target = reader.GetAttribute("Target");
            var targetMode = reader.GetAttribute("TargetMode");
            if (string.IsNullOrWhiteSpace(target)
                || string.Equals(targetMode, "External", StringComparison.OrdinalIgnoreCase)
                || !type.Contains("notesSlide", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            notesPath = SafeArchiveReader.ResolveSafeArchiveEntryPath("ppt/slides", target);
            if (notesPath is not null)
            {
                break;
            }
        }

        if (notesPath is null)
        {
            return [];
        }

        var notesEntry = SafeArchiveReader.FindEntryIgnoreCase(archive, notesPath);
        if (notesEntry is null)
        {
            return [];
        }

        var notesBytes = SafeArchiveReader.ReadEntryBytesSafe(notesEntry, ref totalRead);
        return ExtractDrawingParagraphs(notesBytes);
    }

    private static List<string> ExtractDrawingParagraphs(byte[] xmlBytes)
    {
        using var ms = new MemoryStream(xmlBytes, writable: false);
        using var reader = XmlReader.Create(ms, SafeArchiveReader.CreateSafeXmlReaderSettings());
        var xdoc = XDocument.Load(reader, LoadOptions.None);

        var lines = new List<string>();
        foreach (var p in xdoc.Descendants(DrawingNs + "p"))
        {
            var sb = new StringBuilder();
            foreach (var t in p.Descendants(DrawingNs + "t"))
            {
                sb.Append(t.Value);
            }

            var line = sb.ToString().Replace('\r', ' ').Replace('\n', ' ').Trim();
            if (!string.IsNullOrEmpty(line))
            {
                lines.Add(line);
            }
        }

        return lines;
    }

    [GeneratedRegex(@"^ppt/slides/slide(\d+)\.xml$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SlideFileRegex();
}
