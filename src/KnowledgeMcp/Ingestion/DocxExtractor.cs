using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;

namespace KnowledgeMcp.Ingestion;

internal static class DocxExtractor
{
    private const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private static readonly XNamespace W = WordNs;

    public static string ExtractToMarkdown(string filePath)
    {
        using var archive = SafeArchiveReader.OpenSafeZip(filePath);
        long totalRead = 0;

        var docEntry = SafeArchiveReader.FindEntryIgnoreCase(archive, "word/document.xml");
        if (docEntry is null)
        {
            return string.Empty;
        }

        var bytes = SafeArchiveReader.ReadEntryBytesSafe(docEntry, ref totalRead);
        using var ms = new MemoryStream(bytes, writable: false);
        using var reader = XmlReader.Create(ms, SafeArchiveReader.CreateSafeXmlReaderSettings());

        var xdoc = XDocument.Load(reader, LoadOptions.None);
        var body = xdoc.Root?.Element(W + "body");
        if (body is null)
        {
            return string.Empty;
        }

        var blocks = new List<string>();
        foreach (var child in body.Elements())
        {
            if (child.Name == W + "p")
            {
                var para = FormatParagraph(child);
                if (!string.IsNullOrWhiteSpace(para))
                {
                    blocks.Add(para);
                }
            }
            else if (child.Name == W + "tbl")
            {
                var table = FormatTable(child);
                if (!string.IsNullOrWhiteSpace(table))
                {
                    blocks.Add(table);
                }
            }
        }

        return string.Join("\n\n", blocks).TrimEnd();
    }

    private static string FormatParagraph(XElement paragraph)
    {
        var text = ExtractParagraphText(paragraph);
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var pPr = paragraph.Element(W + "pPr");
        var headingLevel = DetectHeadingLevel(pPr);
        if (headingLevel is >= 1 and <= 6)
        {
            return $"{new string('#', headingLevel)} {text}";
        }

        if (pPr?.Element(W + "numPr") is not null)
        {
            return $"- {text}";
        }

        return text;
    }

    private static int DetectHeadingLevel(XElement? pPr)
    {
        if (pPr is null)
        {
            return 0;
        }

        var styleVal = pPr.Element(W + "pStyle")?.Attribute(W + "val")?.Value?.Trim();
        if (!string.IsNullOrEmpty(styleVal))
        {
            if (string.Equals(styleVal, "Title", StringComparison.OrdinalIgnoreCase))
            {
                return 1;
            }

            if (string.Equals(styleVal, "Subtitle", StringComparison.OrdinalIgnoreCase))
            {
                return 2;
            }

            if (styleVal.StartsWith("Heading", StringComparison.OrdinalIgnoreCase))
            {
                var suffix = styleVal["Heading".Length..].Trim();
                if (int.TryParse(suffix, NumberStyles.Integer, CultureInfo.InvariantCulture, out var lvl) && lvl is >= 1 and <= 6)
                {
                    return lvl;
                }
            }
            else if (int.TryParse(styleVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericStyle) && numericStyle is >= 1 and <= 6)
            {
                return numericStyle;
            }
        }

        var outlineVal = pPr.Element(W + "outlineLvl")?.Attribute(W + "val")?.Value?.Trim();
        if (int.TryParse(outlineVal, NumberStyles.Integer, CultureInfo.InvariantCulture, out var outline) && outline is >= 0 and <= 5)
        {
            return outline + 1;
        }

        return 0;
    }

    private static string FormatTable(XElement tbl)
    {
        var rows = new List<IReadOnlyList<string>>();
        foreach (var tr in tbl.Elements(W + "tr"))
        {
            var cells = new List<string>();
            foreach (var tc in tr.Elements(W + "tc"))
            {
                var parts = new List<string>();
                foreach (var p in tc.Elements(W + "p"))
                {
                    var t = ExtractParagraphText(p);
                    if (!string.IsNullOrWhiteSpace(t))
                    {
                        parts.Add(t);
                    }
                }

                cells.Add(string.Join(" ", parts));
            }

            if (cells.Count > 0)
            {
                rows.Add(cells);
            }
        }

        return SafeArchiveReader.FormatMarkdownTable(rows);
    }

    private static string ExtractParagraphText(XElement paragraph)
    {
        var sb = new StringBuilder();
        foreach (var node in paragraph.Descendants())
        {
            if (node.Name == W + "t")
            {
                sb.Append(node.Value);
            }
            else if (node.Name == W + "tab")
            {
                sb.Append(' ');
            }
            else if (node.Name == W + "br" || node.Name == W + "cr")
            {
                sb.Append(' ');
            }
        }

        return sb.ToString().Trim();
    }
}
