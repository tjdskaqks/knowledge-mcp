using System.Text;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Content;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;
using UglyToad.PdfPig.Exceptions;

namespace KnowledgeMcp.Ingestion;

internal sealed record PdfExtractResult(
    bool Success,
    string? Title,
    string Markdown,
    int PageCount,
    bool IsLikelyScanned,
    string? Warning = null,
    bool UsedOcr = false,
    string? OcrEngine = null);

internal static class PdfExtractor
{
    public const long MaxFileBytes = 50L * 1024 * 1024;
    public const int MaxPages = 200;
    public const int MaxBodyChars = 480_000;
    public const int MaxScannedOcrPages = 20;
    private const int MaxImagesPerScannedPage = 3;
    private const int MaxEmbeddedImageBytes = 15 * 1024 * 1024;

    public static async Task<PdfExtractResult> ExtractToMarkdownAsync(
        string filePath,
        bool allowOcrFallback = true,
        string? pathEnvOverride = null,
        Func<string, CancellationToken, Task<OcrExtractResult>>? ocrRunner = null,
        bool skipOsNativeOcr = false,
        CancellationToken ct = default)
    {
        var info = new FileInfo(filePath);
        if (!info.Exists)
        {
            return new PdfExtractResult(false, null, string.Empty, 0, false, $"PDF file not found: {filePath}");
        }

        if (info.Length > MaxFileBytes)
        {
            return new PdfExtractResult(false, null, string.Empty, 0, false, $"PDF exceeds maximum allowed size of {MaxFileBytes / (1024 * 1024)} MB.");
        }

        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var document = PdfDocument.Open(stream, new ParsingOptions
            {
                UseLenientParsing = true,
                SkipMissingFonts = true
            });

            var rawTitle = document.Information?.Title?.Trim();
            string? title = !string.IsNullOrWhiteSpace(rawTitle)
                && rawTitle.Length <= 200
                && !string.Equals(rawTitle, "untitled", StringComparison.OrdinalIgnoreCase)
                ? rawTitle.Replace('\r', ' ').Replace('\n', ' ').Trim()
                : null;

            var totalPages = document.NumberOfPages;
            var sb = new StringBuilder();
            var nonWhitespaceChars = 0;
            var pagesToProcess = Math.Min(totalPages, MaxPages);
            var charLimitReached = false;

            for (var pageNum = 1; pageNum <= pagesToProcess; pageNum++)
            {
                ct.ThrowIfCancellationRequested();
                var page = document.GetPage(pageNum);
                var pageText = ExtractPageText(page);
                if (string.IsNullOrWhiteSpace(pageText))
                {
                    continue;
                }

                nonWhitespaceChars += CountNonWhitespace(pageText);

                if (sb.Length > 0)
                {
                    sb.Append("\n\n");
                }

                sb.Append("## Page ").Append(pageNum).Append("\n\n").Append(pageText);

                if (sb.Length >= MaxBodyChars)
                {
                    charLimitReached = true;
                    break;
                }
            }

            if (totalPages > 0 && nonWhitespaceChars < 20)
            {
                if (allowOcrFallback)
                {
                    var ocrResult = await TryOcrScannedPdfAsync(
                        document,
                        totalPages,
                        pathEnvOverride,
                        ocrRunner,
                        skipOsNativeOcr,
                        ct);

                    if (ocrResult.Success)
                    {
                        return new PdfExtractResult(
                            Success: true,
                            Title: title,
                            Markdown: ocrResult.Markdown,
                            PageCount: totalPages,
                            IsLikelyScanned: false,
                            Warning: ocrResult.Warning,
                            UsedOcr: true,
                            OcrEngine: ocrResult.Engine);
                    }
                }

                var warning = $"PDF '{Path.GetFileName(filePath)}' has {totalPages} page(s) but <20 extractable text chars (likely scanned/image-only PDF).";
                var fallbackBody =
                    $"## PDF Metadata\n\n" +
                    $"- Pages: {totalPages}\n" +
                    $"- Extractable text: 0 chars (scanned or image-only PDF; install tesseract-ocr on Linux or use Windows/macOS built-in OCR to index scanned pages)";
                return new PdfExtractResult(true, title, fallbackBody, totalPages, IsLikelyScanned: true, Warning: warning);
            }

            if (totalPages > MaxPages && !charLimitReached)
            {
                sb.Append($"\n\n_[truncated: showing first {MaxPages} of {totalPages} pages]_");
            }

            return new PdfExtractResult(true, title, sb.ToString().TrimEnd(), totalPages, IsLikelyScanned: false);
        }
        catch (PdfDocumentEncryptedException)
        {
            return new PdfExtractResult(false, null, string.Empty, 0, false, $"Skipped password-protected/encrypted PDF: '{Path.GetFileName(filePath)}'.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new PdfExtractResult(false, null, string.Empty, 0, false, $"Failed to parse PDF '{Path.GetFileName(filePath)}': {ex.Message}");
        }
    }

    private static async Task<(bool Success, string Markdown, string? Engine, string? Warning)> TryOcrScannedPdfAsync(
        PdfDocument document,
        int totalPages,
        string? pathEnvOverride,
        Func<string, CancellationToken, Task<OcrExtractResult>>? ocrRunner,
        bool skipOsNativeOcr,
        CancellationToken ct)
    {
        var maxPages = Math.Min(totalPages, MaxScannedOcrPages);
        var sb = new StringBuilder();
        var extractedChars = 0;
        string? usedEngine = null;

        for (var pageNum = 1; pageNum <= maxPages; pageNum++)
        {
            ct.ThrowIfCancellationRequested();
            var page = document.GetPage(pageNum);
            var pageChunks = new List<string>();
            var imgCount = 0;

            foreach (var img in page.GetImages())
            {
                if (imgCount >= MaxImagesPerScannedPage)
                {
                    break;
                }

                if (!TryExtractDecodableImage(img, out var bytes, out var ext))
                {
                    continue;
                }

                imgCount++;
                var tempPath = Path.Combine(Path.GetTempPath(), $"kmcp_pdf_{Guid.NewGuid():N}{ext}");
                try
                {
                    await File.WriteAllBytesAsync(tempPath, bytes, ct);
                    var ocr = await LocalOcrEngine.ExtractTextAsync(
                        tempPath,
                        pathEnvOverride: pathEnvOverride,
                        ocrRunner: ocrRunner,
                        skipOsNative: skipOsNativeOcr,
                        ct: ct);

                    if (ocr.Succeeded && !string.IsNullOrWhiteSpace(ocr.Text))
                    {
                        var safeText = ImageExtractor.NeutralizePromptInjectionsInUntrustedOcr(ocr.Text);
                        if (!string.IsNullOrWhiteSpace(safeText))
                        {
                            pageChunks.Add(safeText);
                            usedEngine ??= ocr.Engine ?? "local-ocr";
                        }
                    }
                    else if (ocr.Engine is null && ocrRunner is null)
                    {
                        // No OCR engine installed on this host — stop retrying remaining pages immediately.
                        return (false, string.Empty, null, ocr.Warning);
                    }
                }
                finally
                {
                    try
                    {
                        File.Delete(tempPath);
                    }
                    catch (IOException)
                    {
                        // Ignore transient cleanup failure.
                    }
                }
            }

            if (pageChunks.Count > 0)
            {
                var joined = string.Join("\n\n", pageChunks);
                extractedChars += CountNonWhitespace(joined);
                if (sb.Length > 0)
                {
                    sb.Append("\n\n");
                }

                sb.Append("## Page ").Append(pageNum).Append("\n\n").Append(joined);
                if (sb.Length >= MaxBodyChars)
                {
                    break;
                }
            }
        }

        if (extractedChars < 5)
        {
            return (false, string.Empty, usedEngine, null);
        }

        string? truncWarning = null;
        if (totalPages > MaxScannedOcrPages)
        {
            sb.Append($"\n\n_[scanned PDF OCR truncated: processed first {MaxScannedOcrPages} of {totalPages} pages via {usedEngine}]_");
            truncWarning = $"Scanned PDF OCR processed first {MaxScannedOcrPages} of {totalPages} pages.";
        }

        return (true, sb.ToString().TrimEnd(), usedEngine, truncWarning);
    }

    private static bool TryExtractDecodableImage(IPdfImage image, out byte[] bytes, out string ext)
    {
        bytes = [];
        ext = string.Empty;

        try
        {
            if (image.TryGetPng(out var pngBytes) && pngBytes is { Length: > 24 and <= MaxEmbeddedImageBytes })
            {
                bytes = pngBytes;
                ext = ".png";
                return true;
            }
        }
        catch (Exception)
        {
            // Fall through to raw JPEG header check.
        }

        var raw = image.RawBytes;
        if (raw.Length is > 24 and <= MaxEmbeddedImageBytes
            && raw[0] == 0xFF && raw[1] == 0xD8 && raw[2] == 0xFF)
        {
            bytes = raw.ToArray();
            ext = ".jpg";
            return true;
        }

        return false;
    }

    private static string ExtractPageText(Page page)
    {
        var text = ContentOrderTextExtractor.GetText(page);
        if (string.IsNullOrWhiteSpace(text))
        {
            text = page.Text;
        }

        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var normalized = text.Replace("\r\n", "\n", StringComparison.Ordinal).Replace('\r', '\n');
        var sb = new StringBuilder(normalized.Length);
        var blankStreak = 0;

        foreach (var rawLine in normalized.AsSpan().EnumerateLines())
        {
            var trimmed = rawLine.Trim();
            if (trimmed.IsEmpty)
            {
                blankStreak++;
                if (blankStreak <= 1 && sb.Length > 0)
                {
                    sb.Append('\n');
                }

                continue;
            }

            blankStreak = 0;
            if (sb.Length > 0 && sb[^1] != '\n')
            {
                sb.Append('\n');
            }

            sb.Append(trimmed);
        }

        return sb.ToString().Trim();
    }

    private static int CountNonWhitespace(string text)
    {
        var count = 0;
        foreach (var ch in text)
        {
            if (!char.IsWhiteSpace(ch))
            {
                count++;
            }
        }

        return count;
    }
}
