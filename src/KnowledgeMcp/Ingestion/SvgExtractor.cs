using System.Text;
using System.Xml;

namespace KnowledgeMcp.Ingestion;

internal sealed record SvgExtractResult(string? Title, string Markdown);

internal static class SvgExtractor
{
    public const long MaxFileBytes = 10L * 1024 * 1024;

    public static SvgExtractResult ExtractToMarkdown(string filePath)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists)
        {
            throw new FileNotFoundException($"SVG file not found: {filePath}", filePath);
        }

        if (info.Length > MaxFileBytes)
        {
            throw new InvalidDataException($"SVG exceeds maximum allowed size of {MaxFileBytes / (1024 * 1024)} MB.");
        }

        using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using var reader = XmlReader.Create(stream, SafeArchiveReader.CreateSafeXmlReaderSettings());

        string? title = null;
        string? desc = null;
        string? width = null;
        string? height = null;
        string? viewBox = null;
        var textLabels = new List<string>();
        var seenLabels = new HashSet<string>(StringComparer.Ordinal);

        var textDepth = 0;
        var inTitle = false;
        var inDesc = false;
        var currentText = new StringBuilder();
        var titleBuf = new StringBuilder();
        var descBuf = new StringBuilder();

        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Element)
            {
                var local = reader.LocalName;
                if (string.Equals(local, "svg", StringComparison.OrdinalIgnoreCase) && viewBox is null && width is null)
                {
                    width = reader.GetAttribute("width");
                    height = reader.GetAttribute("height");
                    viewBox = reader.GetAttribute("viewBox");
                }
                else if (string.Equals(local, "title", StringComparison.OrdinalIgnoreCase) && title is null && !reader.IsEmptyElement)
                {
                    inTitle = true;
                    titleBuf.Clear();
                }
                else if (string.Equals(local, "desc", StringComparison.OrdinalIgnoreCase) && desc is null && !reader.IsEmptyElement)
                {
                    inDesc = true;
                    descBuf.Clear();
                }
                else if (string.Equals(local, "text", StringComparison.OrdinalIgnoreCase) && !reader.IsEmptyElement)
                {
                    textDepth++;
                    if (textDepth == 1)
                    {
                        currentText.Clear();
                    }
                }
            }
            else if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA)
            {
                var chunk = reader.Value;
                if (inTitle)
                {
                    titleBuf.Append(chunk);
                }
                else if (inDesc)
                {
                    descBuf.Append(chunk);
                }
                else if (textDepth > 0 && !string.IsNullOrWhiteSpace(chunk))
                {
                    if (currentText.Length > 0 && !char.IsWhiteSpace(currentText[^1]))
                    {
                        currentText.Append(' ');
                    }

                    currentText.Append(chunk.Trim());
                }
            }
            else if (reader.NodeType == XmlNodeType.EndElement)
            {
                if (inTitle && string.Equals(reader.LocalName, "title", StringComparison.OrdinalIgnoreCase))
                {
                    inTitle = false;
                    title = titleBuf.ToString().Trim();
                }
                else if (inDesc && string.Equals(reader.LocalName, "desc", StringComparison.OrdinalIgnoreCase))
                {
                    inDesc = false;
                    desc = descBuf.ToString().Trim();
                }
                else if (string.Equals(reader.LocalName, "text", StringComparison.OrdinalIgnoreCase) && textDepth > 0)
                {
                    textDepth--;
                    if (textDepth == 0)
                    {
                        var label = currentText.ToString().Replace('\r', ' ').Replace('\n', ' ').Trim();
                        if (!string.IsNullOrEmpty(label) && seenLabels.Add(label))
                        {
                            textLabels.Add(label);
                        }

                        currentText.Clear();
                    }
                }
            }
        }

        var sb = new StringBuilder();
        sb.Append("## SVG Metadata\n\n");
        sb.Append("- Format: SVG (vector graphic)\n");
        if (!string.IsNullOrWhiteSpace(width) || !string.IsNullOrWhiteSpace(height))
        {
            sb.Append("- Dimensions: ").Append(width ?? "?").Append(" x ").Append(height ?? "?").Append('\n');
        }

        if (!string.IsNullOrWhiteSpace(viewBox))
        {
            sb.Append("- ViewBox: `").Append(viewBox.Trim()).Append("`\n");
        }

        if (!string.IsNullOrWhiteSpace(desc))
        {
            sb.Append("- Description: ").Append(desc.Replace('\r', ' ').Replace('\n', ' ')).Append('\n');
        }

        if (textLabels.Count > 0)
        {
            sb.Append("\n## SVG Text Content\n\n");
            foreach (var label in textLabels)
            {
                sb.Append("- ").Append(label).Append('\n');
            }
        }

        return new SvgExtractResult(string.IsNullOrWhiteSpace(title) ? null : title, sb.ToString().TrimEnd());
    }
}
