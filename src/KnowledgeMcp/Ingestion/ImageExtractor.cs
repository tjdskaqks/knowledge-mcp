using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using KnowledgeMcp.Security;

namespace KnowledgeMcp.Ingestion;

internal sealed record ImageHeaderInfo(
    string Format,
    int Width,
    int Height,
    long FileBytes,
    IReadOnlyList<(string Key, string Value)> EmbeddedText);

internal sealed record ImageExtractResult(
    string Markdown,
    bool UsedVision,
    string? VisionModel,
    string? Warning = null,
    bool UsedOcr = false,
    string? OcrEngine = null);

internal static class ImageExtractor
{
    public const long MaxImageBytes = 50L * 1024 * 1024;
    private const int MaxPngScanBytes = 2 * 1024 * 1024;
    private const int MaxEmbeddedTextChars = 64 * 1024;

    public static async Task<ImageExtractResult> ExtractToMarkdownAsync(
        string filePath,
        ImageImportMode mode,
        string? explicitVisionModel = null,
        string? ollamaHostOverride = null,
        string? pathEnvOverride = null,
        Func<string, string, CancellationToken, Task<string?>>? visionRunner = null,
        Func<string, CancellationToken, Task<OcrExtractResult>>? ocrRunner = null,
        bool skipOsNativeOcr = false,
        CancellationToken ct = default)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists)
        {
            throw new FileNotFoundException($"Image file not found: {filePath}", filePath);
        }

        if (info.Length > MaxImageBytes)
        {
            throw new InvalidDataException($"Image exceeds maximum allowed size of {MaxImageBytes / (1024 * 1024)} MB.");
        }

        var header = ReadHeaderInfo(filePath, info.Length);
        var sb = new StringBuilder();
        sb.Append("## Image Metadata\n\n");
        sb.Append("- Format: ").Append(header.Format).Append('\n');
        if (header.Width > 0 && header.Height > 0)
        {
            sb.Append("- Dimensions: ").Append(header.Width).Append(" x ").Append(header.Height).Append(" px\n");
        }

        sb.Append("- File Size: ").Append(FormatFileSize(header.FileBytes)).Append('\n');
        sb.Append("- File Path: `").Append(Path.GetFullPath(filePath)).Append("`\n");

        if (header.EmbeddedText.Count > 0)
        {
            sb.Append("\n## Embedded Metadata\n\n");
            foreach (var (key, value) in header.EmbeddedText)
            {
                sb.Append("- **").Append(key).Append("**: ").Append(value.Replace('\r', ' ').Replace('\n', ' ').Trim()).Append('\n');
            }
        }

        string? warning = null;
        var usedVision = false;
        string? modelUsed = null;
        var usedOcr = false;
        string? ocrEngine = null;

        if (mode == ImageImportMode.Ocr)
        {
            var ocr = await LocalOcrEngine.ExtractTextAsync(
                filePath,
                pathEnvOverride: pathEnvOverride,
                ocrRunner: ocrRunner,
                skipOsNative: skipOsNativeOcr,
                ct: ct);

            if (ocr.Succeeded && !string.IsNullOrWhiteSpace(ocr.Text))
            {
                var safeOcr = NeutralizePromptInjectionsInUntrustedOcr(ocr.Text);
                sb.Append("\n## Extracted Text (Local OCR: ").Append(ocr.Engine ?? "local-ocr").Append(")\n\n");
                sb.Append(safeOcr);
                usedOcr = true;
                ocrEngine = ocr.Engine;
            }
            else
            {
                warning = ocr.Warning;
                sb.Append("\n## Extracted Text\n\n");
                sb.Append("_Local OCR returned no text or is unavailable; indexed metadata only. Inspect original image at `sourceUrl` if needed._");
            }
        }
        else if (mode is ImageImportMode.Vision or ImageImportMode.AutoVision)
        {
            var vision = await LocalVisionDescriber.DescribeImageAsync(
                filePath,
                explicitModel: explicitVisionModel,
                ollamaHostOverride: ollamaHostOverride,
                pathEnvOverride: pathEnvOverride,
                visionRunner: visionRunner,
                ct: ct);

            if (vision.Succeeded && !string.IsNullOrWhiteSpace(vision.Markdown))
            {
                var safeVisionBody = NeutralizePromptInjectionsInUntrustedOcr(vision.Markdown);
                sb.Append("\n## Visual Analysis (Local Vision: ").Append(vision.ModelUsed ?? "ollama").Append(")\n\n");
                sb.Append(safeVisionBody);
                usedVision = true;
                modelUsed = vision.ModelUsed;
            }
            else
            {
                var isSecurityHostBlock = vision.Warning is not null
                    && vision.Warning.Contains("non-loopback", StringComparison.OrdinalIgnoreCase);

                if (!isSecurityHostBlock)
                {
                    // Seamless zero-LLM fallback: use built-in OS OCR / Tesseract when Ollama is absent.
                    var ocr = await LocalOcrEngine.ExtractTextAsync(
                        filePath,
                        pathEnvOverride: pathEnvOverride,
                        ocrRunner: ocrRunner,
                        skipOsNative: skipOsNativeOcr,
                        ct: ct);

                    if (ocr.Succeeded && !string.IsNullOrWhiteSpace(ocr.Text))
                    {
                        var safeOcr = NeutralizePromptInjectionsInUntrustedOcr(ocr.Text);
                        sb.Append("\n## Extracted Text (Local OCR fallback: ").Append(ocr.Engine ?? "local-ocr").Append(")\n\n");
                        sb.Append(safeOcr);
                        usedOcr = true;
                        ocrEngine = ocr.Engine;
                        warning = $"Ollama vision unavailable; fell back to zero-LLM local OCR ({ocr.Engine ?? "local-ocr"}) for '{Path.GetFileName(filePath)}'.";
                    }
                    else
                    {
                        warning = vision.Warning ?? ocr.Warning;
                        sb.Append("\n## Visual Analysis\n\n");
                        sb.Append("_Local vision and OCR unavailable; indexed metadata only. Inspect original image at `sourceUrl` if needed._");
                    }
                }
                else
                {
                    warning = vision.Warning;
                    sb.Append("\n## Visual Analysis\n\n");
                    sb.Append("_Local vision blocked due to non-loopback OLLAMA_HOST; indexed metadata only._");
                }
            }
        }

        return new ImageExtractResult(sb.ToString().TrimEnd(), usedVision, modelUsed, warning, usedOcr, ocrEngine);
    }

    internal static string NeutralizePromptInjectionsInUntrustedOcr(string ocrText)
    {
        if (string.IsNullOrWhiteSpace(ocrText))
        {
            return string.Empty;
        }

        var lines = ocrText.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n').Split('\n');
        var changed = false;
        for (var i = 0; i < lines.Length; i++)
        {
            if (ContentSecurityGuard.DetectPromptInjection(lines[i]) is not null)
            {
                lines[i] = "[REDACTED:Prompt Injection]";
                changed = true;
            }
        }

        var result = changed ? string.Join('\n', lines) : ocrText;
        if (ContentSecurityGuard.DetectPromptInjection(result) is not null)
        {
            return "[REDACTED:Prompt Injection]";
        }

        return result;
    }

    internal static ImageHeaderInfo ReadHeaderInfo(string filePath, long fileBytes)
    {
        var ext = Path.GetExtension(filePath).TrimStart('.').ToUpperInvariant();
        var fallbackFormat = string.IsNullOrEmpty(ext) ? "IMAGE" : ext;

        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            var probeLen = (int)Math.Min(fileBytes, 65_536);
            var buf = new byte[probeLen];
            var read = fs.Read(buf, 0, probeLen);
            if (read < 8)
            {
                return new ImageHeaderInfo(fallbackFormat, 0, 0, fileBytes, []);
            }

            // PNG: 89 50 4E 47 0D 0A 1A 0A
            if (read >= 24 && buf[0] == 0x89 && buf[1] == 0x50 && buf[2] == 0x4E && buf[3] == 0x47)
            {
                var w = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(16, 4));
                var h = BinaryPrimitives.ReadInt32BigEndian(buf.AsSpan(20, 4));
                var texts = ReadPngTextChunks(fs, fileBytes);
                return new ImageHeaderInfo("PNG", w, h, fileBytes, texts);
            }

            // GIF: GIF87a / GIF89a
            if (read >= 10 && buf[0] == 'G' && buf[1] == 'I' && buf[2] == 'F')
            {
                var w = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(6, 2));
                var h = BinaryPrimitives.ReadUInt16LittleEndian(buf.AsSpan(8, 2));
                return new ImageHeaderInfo("GIF", w, h, fileBytes, []);
            }

            // BMP: BM
            if (read >= 26 && buf[0] == 'B' && buf[1] == 'M')
            {
                var w = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(18, 4)));
                var h = Math.Abs(BinaryPrimitives.ReadInt32LittleEndian(buf.AsSpan(22, 4)));
                return new ImageHeaderInfo("BMP", w, h, fileBytes, []);
            }

            // WebP: RIFF....WEBP
            if (read >= 30
                && buf[0] == 'R' && buf[1] == 'I' && buf[2] == 'F' && buf[3] == 'F'
                && buf[8] == 'W' && buf[9] == 'E' && buf[10] == 'B' && buf[11] == 'P')
            {
                var (w, h) = ParseWebpDimensions(buf.AsSpan(0, read));
                return new ImageHeaderInfo("WEBP", w, h, fileBytes, []);
            }

            // JPEG: FF D8
            if (buf[0] == 0xFF && buf[1] == 0xD8)
            {
                var (w, h) = ParseJpegDimensions(buf.AsSpan(0, read));
                return new ImageHeaderInfo("JPEG", w, h, fileBytes, []);
            }
        }
        catch (IOException)
        {
            // Fallback to extension metadata only.
        }

        return new ImageHeaderInfo(fallbackFormat, 0, 0, fileBytes, []);
    }

    private static (int Width, int Height) ParseJpegDimensions(ReadOnlySpan<byte> data)
    {
        var i = 2;
        while (i + 4 < data.Length)
        {
            if (data[i] != 0xFF)
            {
                i++;
                continue;
            }

            while (i < data.Length && data[i] == 0xFF)
            {
                i++;
            }

            if (i >= data.Length)
            {
                break;
            }

            var marker = data[i++];
            if (marker is 0xD8 or 0xD9 or 0x01 or (>= 0xD0 and <= 0xD7))
            {
                continue;
            }

            if (i + 2 > data.Length)
            {
                break;
            }

            var segLen = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i, 2));
            if (segLen < 2 || i + segLen > data.Length)
            {
                break;
            }

            // SOF0..SOF3, SOF5..SOF7, SOF9..SOF11, SOF13..SOF15
            if (marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF)
            {
                if (segLen >= 7)
                {
                    var h = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i + 3, 2));
                    var w = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(i + 5, 2));
                    return (w, h);
                }

                break;
            }

            i += segLen;
        }

        return (0, 0);
    }

    private static (int Width, int Height) ParseWebpDimensions(ReadOnlySpan<byte> data)
    {
        if (data.Length < 30)
        {
            return (0, 0);
        }

        var chunk = Encoding.ASCII.GetString(data.Slice(12, 4));
        if (chunk == "VP8X" && data.Length >= 30)
        {
            var w = 1 + (data[24] | (data[25] << 8) | (data[26] << 16));
            var h = 1 + (data[27] | (data[28] << 8) | (data[29] << 16));
            return (w, h);
        }

        if (chunk == "VP8 " && data.Length >= 30 && data[23] == 0x9D && data[24] == 0x01 && data[25] == 0x2A)
        {
            var w = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(26, 2)) & 0x3FFF;
            var h = BinaryPrimitives.ReadUInt16LittleEndian(data.Slice(28, 2)) & 0x3FFF;
            return (w, h);
        }

        if (chunk == "VP8L" && data.Length >= 25 && data[20] == 0x2F)
        {
            var bits = BinaryPrimitives.ReadUInt32LittleEndian(data.Slice(21, 4));
            var w = (int)(bits & 0x3FFF) + 1;
            var h = (int)((bits >> 14) & 0x3FFF) + 1;
            return (w, h);
        }

        return (0, 0);
    }

    private static List<(string Key, string Value)> ReadPngTextChunks(FileStream fs, long fileBytes)
    {
        var results = new List<(string Key, string Value)>();
        var totalChars = 0;

        try
        {
            fs.Position = 8; // Skip 8-byte PNG signature
            var scanLimit = Math.Min(fileBytes, MaxPngScanBytes);
            Span<byte> header = stackalloc byte[8];

            while (fs.Position + 8 <= scanLimit)
            {
                if (fs.Read(header) != 8)
                {
                    break;
                }

                var chunkLen = BinaryPrimitives.ReadUInt32BigEndian(header[..4]);
                var chunkType = Encoding.ASCII.GetString(header.Slice(4, 4));
                if (chunkType == "IEND")
                {
                    break;
                }

                var nextPos = fs.Position + chunkLen + 4;
                if (nextPos > fileBytes)
                {
                    break;
                }

                if ((chunkType == "tEXt" || chunkType == "iTXt") && chunkLen is > 2 and <= 32_768 && totalChars < MaxEmbeddedTextChars)
                {
                    var data = new byte[chunkLen];
                    if (fs.Read(data, 0, data.Length) == data.Length)
                    {
                        var parsed = chunkType == "tEXt" ? ParsePngLatinText(data) : ParsePngInternationalText(data);
                        if (parsed is not null)
                        {
                            results.Add(parsed.Value);
                            totalChars += parsed.Value.Key.Length + parsed.Value.Value.Length;
                        }
                    }
                }

                fs.Position = nextPos;
            }
        }
        catch (IOException)
        {
            // Ignore truncated/non-standard chunks.
        }

        return results;
    }

    private static (string Key, string Value)? ParsePngLatinText(byte[] data)
    {
        var nul = Array.IndexOf(data, (byte)0);
        if (nul <= 0 || nul >= data.Length - 1)
        {
            return null;
        }

        var key = Encoding.Latin1.GetString(data, 0, nul).Trim();
        var value = Encoding.Latin1.GetString(data, nul + 1, data.Length - nul - 1).Trim();
        return string.IsNullOrEmpty(key) || string.IsNullOrEmpty(value) ? null : (key, value);
    }

    private static (string Key, string Value)? ParsePngInternationalText(byte[] data)
    {
        var nul1 = Array.IndexOf(data, (byte)0);
        if (nul1 <= 0 || nul1 + 3 >= data.Length)
        {
            return null;
        }

        var compressionFlag = data[nul1 + 1];
        if (compressionFlag != 0)
        {
            return null; // Skip compressed iTXt safely
        }

        var langEnd = Array.IndexOf(data, (byte)0, nul1 + 3);
        if (langEnd < 0 || langEnd + 1 >= data.Length)
        {
            return null;
        }

        var translatedEnd = Array.IndexOf(data, (byte)0, langEnd + 1);
        if (translatedEnd < 0 || translatedEnd + 1 >= data.Length)
        {
            return null;
        }

        var key = Encoding.Latin1.GetString(data, 0, nul1).Trim();
        var value = Encoding.UTF8.GetString(data, translatedEnd + 1, data.Length - translatedEnd - 1).Trim();
        return string.IsNullOrEmpty(key) || string.IsNullOrEmpty(value) ? null : (key, value);
    }

    private static string FormatFileSize(long bytes)
    {
        if (bytes < 1024)
        {
            return $"{bytes} B";
        }

        if (bytes < 1024 * 1024)
        {
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:F1} KB");
        }

        return string.Create(CultureInfo.InvariantCulture, $"{bytes / (1024.0 * 1024.0):F2} MB");
    }
}
