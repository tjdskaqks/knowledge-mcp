using System.Collections.Frozen;
using System.Text;
using KnowledgeMcp.Security;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Ingestion;

public enum ImageImportMode
{
    Skip,
    MetadataOnly,
    Ocr,
    Vision,
    AutoVision
}

public sealed record DocumentImportOptions(
    bool MarkdownOnly = false,
    ImageImportMode ImageMode = ImageImportMode.Skip,
    string? VisionModel = null,
    bool Force = false,
    IReadOnlyDictionary<string, NoteSourceMetadata>? ExistingNotes = null,
    Func<string, string, CancellationToken, Task<string?>>? VisionRunner = null,
    string? OllamaHostOverride = null,
    string? PathEnvOverride = null,
    Func<string, CancellationToken, Task<OcrExtractResult>>? OcrRunner = null,
    bool SkipOsNativeOcr = false);

public sealed record DocumentImportBatchResult(
    IReadOnlyList<KnowledgeDocument> Documents,
    IReadOnlySet<string> ActiveDiskIds,
    int SkippedUnchangedPreCheck,
    int SkippedImages,
    int SkippedUnsupported,
    int FailedFiles,
    int VisionIndexed,
    IReadOnlyList<string> Warnings,
    int OcrIndexed = 0);

public static class DocumentImporter
{
    public const string ReadOnlyMirrorSentinelFile = "READ_ONLY_MIRROR.md";

    public static bool IsReadOnlyMirrorDirectory(string directoryPath)
        => !string.IsNullOrWhiteSpace(directoryPath)
           && Directory.Exists(directoryPath)
           && File.Exists(Path.Combine(directoryPath, ReadOnlyMirrorSentinelFile));

    public const int MaxStoredBodyChars = 480_000;
    private const long MaxPlainTextBytes = 20L * 1024 * 1024;
    private static readonly char[] BracketChars = ['[', ']'];

    private static readonly FrozenSet<string> IgnoredDirectoryNames = new[]
    {
        ".git", "node_modules", "bin", "obj", ".vs", ".venv", "__pycache__", "TestResults", ".idea"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> TextAndOfficeExtensions = new[]
    {
        ".md", ".txt", ".pdf", ".xlsx", ".csv", ".tsv", ".docx", ".pptx", ".svg"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> RasterImageExtensions = new[]
    {
        ".png", ".jpg", ".jpeg", ".webp", ".gif", ".bmp"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> LegacyUnsupportedExtensions = new[]
    {
        ".xls", ".doc", ".ppt"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public static async Task<DocumentImportBatchResult> ImportPathAsync(
        string targetPath,
        DocumentImportOptions? options = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(targetPath))
        {
            throw new FileNotFoundException("Target path must not be empty.");
        }

        options ??= new DocumentImportOptions();
        var fullTarget = Path.GetFullPath(targetPath);

        if (File.Exists(fullTarget))
        {
            var effectiveMode = options.ImageMode == ImageImportMode.Skip && IsRasterImage(Path.GetExtension(fullTarget))
                ? ImageImportMode.AutoVision
                : options.ImageMode;
            var singleOpts = options with { ImageMode = effectiveMode };
            var rootDir = Path.GetDirectoryName(fullTarget) ?? fullTarget;
            return await ImportFilesAsync(rootDir, [fullTarget], isSingleFile: true, singleOpts, ct);
        }

        if (!Directory.Exists(fullTarget))
        {
            throw new DirectoryNotFoundException($"Notes or document path not found: {targetPath}");
        }

        if (IsReadOnlyMirrorDirectory(fullTarget))
        {
            throw new InvalidOperationException($"Refusing to import from read-only Markdown mirror '{fullTarget}' ({ReadOnlyMirrorSentinelFile} detected). SQLite is the single source of truth.");
        }

        var files = EnumerateCandidateFiles(fullTarget);
        return await ImportFilesAsync(fullTarget, files, isSingleFile: false, options, ct);
    }

    internal static string BuildDocumentId(string relativePath, string extension)
    {
        var relativeWithoutExt = Path.ChangeExtension(relativePath, null) ?? relativePath;
        var extLower = extension.TrimStart('.').ToLowerInvariant();
        if (extLower == "md" || string.IsNullOrEmpty(extLower))
        {
            return $"note:{TextFormatting.Slugify(relativeWithoutExt)}";
        }

        var suffix = $"-{extLower}";
        var maxBase = Math.Max(8, 64 - suffix.Length);
        return $"note:{TextFormatting.Slugify(relativeWithoutExt, maxBase)}{suffix}";
    }

    private static List<string> EnumerateCandidateFiles(string rootDir)
    {
        var files = new List<string>();
        var stack = new Stack<string>();
        stack.Push(rootDir);

        while (stack.Count > 0)
        {
            var dir = stack.Pop();
            try
            {
                foreach (var file in Directory.EnumerateFiles(dir))
                {
                    files.Add(file);
                }

                foreach (var sub in Directory.EnumerateDirectories(dir))
                {
                    var name = Path.GetFileName(sub);
                    if (!IgnoredDirectoryNames.Contains(name))
                    {
                        stack.Push(sub);
                    }
                }
            }
            catch (UnauthorizedAccessException)
            {
                // Skip unreadable subdirectories safely.
            }
        }

        files.Sort(StringComparer.OrdinalIgnoreCase);
        return files;
    }

    private static async Task<DocumentImportBatchResult> ImportFilesAsync(
        string rootDir,
        IReadOnlyList<string> files,
        bool isSingleFile,
        DocumentImportOptions options,
        CancellationToken ct)
    {
        var now = DateTimeOffset.UtcNow;
        var docs = new List<KnowledgeDocument>();
        var activeDiskIds = new HashSet<string>(StringComparer.Ordinal);
        var warnings = new List<string>();
        var skippedUnchanged = 0;
        var skippedImages = 0;
        var skippedUnsupported = 0;
        var failedFiles = 0;
        var visionIndexed = 0;
        var ocrIndexed = 0;

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();

            var ext = Path.GetExtension(file).ToLowerInvariant();
            var isMd = ext == ".md";
            var isRaster = IsRasterImage(ext);

            if (options.MarkdownOnly && !isMd)
            {
                continue;
            }

            if (isRaster && options.ImageMode == ImageImportMode.Skip)
            {
                skippedImages++;
                continue;
            }

            if (!TextAndOfficeExtensions.Contains(ext) && !isRaster)
            {
                if (LegacyUnsupportedExtensions.Contains(ext))
                {
                    skippedUnsupported++;
                    var warn = $"Skipped legacy binary format '{Path.GetFileName(file)}' ({ext}); convert to .xlsx/.docx/.pptx or .pdf to index.";
                    warnings.Add(warn);
                    Console.Error.WriteLine($"[Import] {warn}");
                }
                else if (isSingleFile)
                {
                    skippedUnsupported++;
                    var warn = $"Unsupported file format '{Path.GetFileName(file)}' ({(string.IsNullOrEmpty(ext) ? "no extension" : ext)}).";
                    warnings.Add(warn);
                    Console.Error.WriteLine($"[Import] {warn}");
                }

                continue;
            }

            var relative = isSingleFile ? Path.GetFileName(file) : Path.GetRelativePath(rootDir, file);
            // Workspace Jail: reject symlinks or paths escaping the import root directory
            if (!isSingleFile && !IsPathInsideRoot(rootDir, file))
            {
                skippedUnsupported++;
                var warn = $"Skipped file escaping import root (Workspace Jail): '{relative}'.";
                warnings.Add(warn);
                Console.Error.WriteLine($"[Import][Security] {warn}");
                continue;
            }

            // Skip exported agent_memories markdown files so import-notes never duplicates memories as docs
            if (isMd && IsExportedMemoriesMarkdown(file))
            {
                skippedUnsupported++;
                continue;
            }

            var id = BuildDocumentId(relative, ext);
            activeDiskIds.Add(id);

            var fileUri = new Uri(file).AbsoluteUri;
            var publishedAt = new DateTimeOffset(File.GetLastWriteTimeUtc(file), TimeSpan.Zero);
            var publishedIso = KnowledgeRepository.FormatUtc(publishedAt);

            // Fast O(1) incremental pre-skip before heavy PDF/Office/Vision/OCR extraction
            if (!options.Force
                && options.ExistingNotes is not null
                && options.ExistingNotes.TryGetValue(id, out var existing)
                && string.Equals(existing.SourceUrl, fileUri, StringComparison.OrdinalIgnoreCase)
                && string.Equals(existing.PublishedAt, publishedIso, StringComparison.Ordinal))
            {
                var wantsUpgrade = isRaster && options.ImageMode switch
                {
                    ImageImportMode.Vision => !HasTag(existing.Tags, "vision"),
                    ImageImportMode.Ocr or ImageImportMode.AutoVision => !HasTag(existing.Tags, "vision") && !HasTag(existing.Tags, "ocr"),
                    _ => false
                };

                if (!wantsUpgrade)
                {
                    skippedUnchanged++;
                    continue;
                }
            }

            try
            {
                var extracted = await ExtractSingleFileAsync(file, relative, ext, options, ct);
                if (!extracted.Success)
                {
                    failedFiles++;
                    if (!string.IsNullOrWhiteSpace(extracted.Warning))
                    {
                        warnings.Add(extracted.Warning);
                        Console.Error.WriteLine($"[Import] {extracted.Warning}");
                    }

                    continue;
                }

                if (!string.IsNullOrWhiteSpace(extracted.Warning))
                {
                    warnings.Add(extracted.Warning);
                    Console.Error.WriteLine($"[Import] {extracted.Warning}");
                }

                if (extracted.UsedVision)
                {
                    visionIndexed++;
                }

                if (extracted.UsedOcr)
                {
                    ocrIndexed++;
                }

                var sanitizedBody = SanitizeExtractedContent(extracted.BodyMd, relative);
                if (string.IsNullOrWhiteSpace(sanitizedBody))
                {
                    continue;
                }

                var clampedBody = TextFormatting.TruncateWithBanner(sanitizedBody, MaxStoredBodyChars) ?? sanitizedBody;
                var sanitizedTitle = SanitizeTitle(extracted.Title, Path.GetFileNameWithoutExtension(file));
                var summary = TextFormatting.ExtractSummaryFromMarkdown(clampedBody, sanitizedTitle);

                docs.Add(new KnowledgeDocument(
                    Id: id,
                    Kind: "note",
                    Title: sanitizedTitle,
                    SourceUrl: fileUri,
                    PublishedAt: publishedAt,
                    OneLineSummary: summary,
                    Tags: extracted.Tags,
                    BodyMd: clampedBody.TrimEnd(),
                    CollectedAt: now));
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failedFiles++;
                var warn = $"Failed to import '{relative}': {ex.Message}";
                warnings.Add(warn);
                Console.Error.WriteLine($"[Import] {warn}");
            }
        }

        return new DocumentImportBatchResult(
            Documents: docs,
            ActiveDiskIds: activeDiskIds,
            SkippedUnchangedPreCheck: skippedUnchanged,
            SkippedImages: skippedImages,
            SkippedUnsupported: skippedUnsupported,
            FailedFiles: failedFiles,
            VisionIndexed: visionIndexed,
            Warnings: warnings,
            OcrIndexed: ocrIndexed);
    }

    private sealed record SingleExtractResult(
        bool Success,
        string Title,
        string Tags,
        string BodyMd,
        bool UsedVision = false,
        string? Warning = null,
        bool UsedOcr = false);

    private static async Task<SingleExtractResult> ExtractSingleFileAsync(
        string filePath,
        string relativePath,
        string ext,
        DocumentImportOptions options,
        CancellationToken ct)
    {
        var fallbackTitle = Path.GetFileNameWithoutExtension(filePath);

        switch (ext)
        {
            case ".md":
            {
                var raw = await File.ReadAllTextAsync(filePath, Encoding.UTF8, ct);
                var cleaned = SanitizeExtractedContent(raw, relativePath);
                var (frontmatterTags, title) = ParseMarkdownMetadata(cleaned, fallbackTitle);
                var tags = string.IsNullOrWhiteSpace(frontmatterTags) ? "note,adr" : frontmatterTags;
                return new SingleExtractResult(true, title, tags, cleaned);
            }
            case ".txt":
            {
                var info = new FileInfo(filePath);
                if (info.Length > MaxPlainTextBytes)
                {
                    return new SingleExtractResult(false, fallbackTitle, "note,txt", string.Empty, Warning: $"Skipped oversized text file '{relativePath}' (>20 MB).");
                }

                var raw = await File.ReadAllTextAsync(filePath, Encoding.UTF8, ct);
                return new SingleExtractResult(true, fallbackTitle, "note,txt", raw);
            }
            case ".pdf":
            {
                var pdf = await PdfExtractor.ExtractToMarkdownAsync(
                    filePath,
                    allowOcrFallback: true,
                    pathEnvOverride: options.PathEnvOverride,
                    ocrRunner: options.OcrRunner,
                    skipOsNativeOcr: options.SkipOsNativeOcr,
                    ct: ct);
                if (!pdf.Success)
                {
                    return new SingleExtractResult(false, fallbackTitle, "note,pdf", string.Empty, Warning: pdf.Warning);
                }

                var tags = pdf.UsedOcr
                    ? "note,pdf,ocr"
                    : pdf.IsLikelyScanned ? "note,pdf,scanned" : "note,pdf";
                return new SingleExtractResult(true, pdf.Title ?? fallbackTitle, tags, pdf.Markdown, Warning: pdf.Warning, UsedOcr: pdf.UsedOcr);
            }
            case ".xlsx":
            {
                var md = XlsxExtractor.ExtractToMarkdown(filePath);
                if (string.IsNullOrWhiteSpace(md))
                {
                    return new SingleExtractResult(true, fallbackTitle, "note,xlsx,spreadsheet", "## Sheet: Empty\n\n_Workbook contains no non-empty cells._");
                }

                return new SingleExtractResult(true, fallbackTitle, "note,xlsx,spreadsheet", md);
            }
            case ".csv":
            {
                var md = await DelimitedTableExtractor.ExtractToMarkdownAsync(filePath, ',', ct);
                return new SingleExtractResult(true, fallbackTitle, "note,csv,table", md);
            }
            case ".tsv":
            {
                var md = await DelimitedTableExtractor.ExtractToMarkdownAsync(filePath, '\t', ct);
                return new SingleExtractResult(true, fallbackTitle, "note,tsv,table", md);
            }
            case ".docx":
            {
                var md = DocxExtractor.ExtractToMarkdown(filePath);
                return new SingleExtractResult(true, fallbackTitle, "note,docx,document", md);
            }
            case ".pptx":
            {
                var md = PptxExtractor.ExtractToMarkdown(filePath);
                return new SingleExtractResult(true, fallbackTitle, "note,pptx,presentation", md);
            }
            case ".svg":
            {
                var svg = SvgExtractor.ExtractToMarkdown(filePath);
                return new SingleExtractResult(true, svg.Title ?? fallbackTitle, "note,svg,image", svg.Markdown);
            }
            default:
            {
                var img = await ImageExtractor.ExtractToMarkdownAsync(
                    filePath,
                    mode: options.ImageMode,
                    explicitVisionModel: options.VisionModel,
                    ollamaHostOverride: options.OllamaHostOverride,
                    pathEnvOverride: options.PathEnvOverride,
                    visionRunner: options.VisionRunner,
                    ocrRunner: options.OcrRunner,
                    skipOsNativeOcr: options.SkipOsNativeOcr,
                    ct: ct);

                var extTag = ext.TrimStart('.');
                var tags = img.UsedVision
                    ? $"note,image,{extTag},vision"
                    : img.UsedOcr
                        ? $"note,image,{extTag},ocr"
                        : $"note,image,{extTag}";
                return new SingleExtractResult(true, fallbackTitle, tags, img.Markdown, UsedVision: img.UsedVision, Warning: img.Warning, UsedOcr: img.UsedOcr);
            }
        }
    }

    private static string SanitizeExtractedContent(string rawContent, string relativePath)
    {
        var stripped = ContentSecurityGuard.StripPrivateAndContextTags(rawContent);
        var (redacted, labels) = ContentSecurityGuard.RedactSecrets(stripped);
        if (labels.Count > 0)
        {
            Console.Error.WriteLine($"[Import][Security] Redacted {string.Join(", ", labels)} in '{relativePath}'.");
        }

        return ContentSecurityGuard.StripInvisibleSpoofingChars(redacted);
    }

    private static string SanitizeTitle(string rawTitle, string fallback)
    {
        var stripped = ContentSecurityGuard.StripPrivateAndContextTags(rawTitle);
        var (redacted, _) = ContentSecurityGuard.RedactSecrets(stripped);
        var noBidi = ContentSecurityGuard.StripInvisibleSpoofingChars(redacted);
        var normalized = TextFormatting.CollapseWhitespace(noBidi);
        if (string.IsNullOrEmpty(normalized) || ContentSecurityGuard.IsOnlyRedactedPlaceholder(normalized))
        {
            return fallback;
        }

        return normalized.Length <= 200 ? normalized : normalized[..200].TrimEnd();
    }

    private static bool IsRasterImage(string ext) => RasterImageExtensions.Contains(ext);

    internal static bool IsPathInsideRoot(string rootDir, string filePath)
    {
        try
        {
            var fullRoot = Path.GetFullPath(rootDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            var fullFile = Path.GetFullPath(filePath);
            var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!fullFile.StartsWith(fullRoot + Path.DirectorySeparatorChar, cmp))
            {
                return false;
            }

            // Also resolve symlink target if the file is a reparse point / symlink
            var info = new FileInfo(fullFile);
            if (info.LinkTarget is not null)
            {
                var resolved = info.ResolveLinkTarget(returnFinalTarget: true)?.FullName;
                if (resolved is not null && !resolved.StartsWith(fullRoot + Path.DirectorySeparatorChar, cmp))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    internal static bool IsExportedMemoriesMarkdown(string filePath)
    {
        try
        {
            using var reader = new StreamReader(filePath, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
            var first = reader.ReadLine()?.Trim();
            if (first != "---")
            {
                return false;
            }

            for (var i = 0; i < 12; i++)
            {
                var line = reader.ReadLine()?.Trim();
                if (line is null || line == "---")
                {
                    break;
                }

                if (line.StartsWith("kind:", StringComparison.OrdinalIgnoreCase))
                {
                    var val = line["kind:".Length..].Trim();
                    return string.Equals(val, "agent_memories", StringComparison.OrdinalIgnoreCase);
                }
            }

            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool HasTag(string tags, string expected)
    {
        if (string.IsNullOrWhiteSpace(tags))
        {
            return false;
        }

        foreach (var part in tags.Split([',', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(part, expected, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static (string? Tags, string Title) ParseMarkdownMetadata(string markdown, string fallbackTitle)
    {
        string? tags = null;
        string? title = null;
        var inFrontmatter = false;
        var lineIndex = 0;

        foreach (var rawLine in markdown.AsSpan().EnumerateLines())
        {
            var line = rawLine.Trim();
            if (lineIndex == 0 && line.SequenceEqual("---".AsSpan()))
            {
                inFrontmatter = true;
                lineIndex++;
                continue;
            }

            lineIndex++;

            if (inFrontmatter)
            {
                if (line.SequenceEqual("---".AsSpan()))
                {
                    inFrontmatter = false;
                    continue;
                }

                if (line.StartsWith("tags:".AsSpan(), StringComparison.OrdinalIgnoreCase))
                {
                    var raw = line[5..].Trim().Trim(BracketChars);
                    tags = TextFormatting.CollapseWhitespace(raw.ToString());
                }

                continue;
            }

            if (!line.StartsWith("# ".AsSpan(), StringComparison.Ordinal))
            {
                continue;
            }

            title = TextFormatting.CollapseWhitespace(line[2..].ToString());
            break;
        }

        return (tags, string.IsNullOrWhiteSpace(title) ? fallbackTitle : title);
    }
}
