using System.ComponentModel;
using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Security;
using KnowledgeMcp.Storage;
using ModelContextProtocol.Server;

namespace KnowledgeMcp.Mcp;

public sealed record KnowledgeItemResult(
    bool Found,
    string Id,
    string? Kind = null,
    string? Title = null,
    string? SourceUrl = null,
    string? PublishedAt = null,
    string? Tags = null,
    string? BodyMd = null,
    IReadOnlyList<string>? Headings = null,
    IReadOnlyList<string>? LinkedIds = null,
    string? Message = null);

public sealed record AddedNoteResult(
    string Id,
    string Title,
    string PublishedAt,
    string OneLineSummary,
    string Tags);

[McpServerToolType]
public sealed class KnowledgeTools(
    KnowledgeRepository repository,
    IEmbeddingProvider? embeddingProvider = null,
    ReadCache? cache = null)
{
    public const int MaxItemBodyLength = 32_000;
    public const int MinItemBodyLength = 500;
    public const int CompactSummaryMaxLength = 120;

    [McpServerTool(Name = "search_tech_radar", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Hybrid FTS5 + sqlite-vec (RRF) search over the local knowledge DB. Returns compact IDs, <=240-char summaries, estTokens, and section headings preview (no full body). Pass detail='compact' for minimal index rows. Use get_item(id, section?) only for needed items. Supports English, Korean, and code queries.")]
    public async Task<IReadOnlyList<KnowledgeSummary>> SearchTechRadar(
        [Description("Search keywords or semantic query (English, Korean, or package/symbol names)")] string query,
        [Description("Optional filter: trend | hn | release | skill | note")] string? kind = null,
        [Description("Max results to return (default 5, max 10)")] int limit = 5,
        [Description("Optional detail level: standard (default) | compact (120-char summary, omits headings & tags)")] string detail = "standard",
        CancellationToken ct = default)
    {
        var validatedKind = KnowledgeRepository.NormalizeAndValidateKind(kind);
        var isCompact = ParseCompactDetail(detail);
        var clamped = Math.Clamp(limit, 1, 10);

        IReadOnlyList<KnowledgeSummary> results;
        if (cache is null)
        {
            results = await ExecuteSearchAsync(query, validatedKind, clamped, ct);
        }
        else
        {
            var cacheKey = $"search:{TextFormatting.CollapseWhitespace(query).ToLowerInvariant()}|{validatedKind ?? "*"}|{clamped}|{(embeddingProvider is not null && repository.VectorEnabled ? 1 : 0)}";
            results = await cache.GetOrAddAsync(cacheKey, token => ExecuteSearchAsync(query, validatedKind, clamped, token), ct);
        }

        return isCompact ? ProjectCompact(results) : results;
    }

    private Task<IReadOnlyList<KnowledgeSummary>> ExecuteSearchAsync(
        string query,
        string? validatedKind,
        int clamped,
        CancellationToken ct)
    {
        if (embeddingProvider is not null && repository.VectorEnabled && !string.IsNullOrWhiteSpace(query))
        {
            return repository.SearchHybridAsync(
                query,
                token => embeddingProvider.EmbedQueryAsync(query, token),
                validatedKind,
                clamped,
                ct);
        }

        return repository.SearchAsync(query, validatedKind, clamped, ct);
    }

    [McpServerTool(Name = "get_item", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Fetch markdown body (capped at max_chars, default 32,000), headings TOC, [[wikilink]] references, tags, and source URL for a document ID. Pass section to extract a specific ##/### section, or pass query to extract only the highest-scoring matching excerpts and cut token usage.")]
    public async Task<KnowledgeItemResult> GetItem(
        [Description("Document ID (e.g. hn:123456, gh:owner/repo, rel:owner/repo@v1.0, note:slug)")] string id,
        [Description("Optional markdown heading (##/###) to extract (e.g. 'Breaking Changes'). Omit for full body.")] string? section = null,
        [Description("Optional body char budget clamped to [500, 32000] (default 32000)")] int max_chars = MaxItemBodyLength,
        [Description("Optional focus query to extract only matching heading-aware excerpts within max_chars (Context-Mode style token reduction)")] string? query = null,
        CancellationToken ct = default)
    {
        var doc = await repository.GetByIdAsync(id, ct);
        if (doc is null)
        {
            return new KnowledgeItemResult(Found: false, Id: id, Message: $"Not found: {id}");
        }

        var clampedMaxChars = Math.Clamp(max_chars, MinItemBodyLength, MaxItemBodyLength);
        var headings = TextFormatting.ExtractHeadings(doc.BodyMd);
        var links = TextFormatting.ExtractWikiLinks(doc.BodyMd);
        string? rawBody;
        string? message = null;

        if (!string.IsNullOrWhiteSpace(section))
        {
            rawBody = TextFormatting.ExtractSection(doc.BodyMd, section);
            if (rawBody is null)
            {
                var available = headings.Count > 0 ? string.Join(", ", headings) : "(none)";
                message = $"Section '{section}' not found. Available headings: {available}";
            }
        }
        else
        {
            rawBody = doc.BodyMd;
        }

        if (rawBody is not null && !string.IsNullOrWhiteSpace(query))
        {
            var extracted = TextFormatting.ExtractQuerySnippets(rawBody, query, clampedMaxChars);
            if (extracted is not null)
            {
                rawBody = extracted;
            }
            else
            {
                message = $"No excerpts matched query '{TextFormatting.CollapseWhitespace(query)}'; returning prefix.";
            }
        }

        var bodyMd = rawBody is null || rawBody.Length <= clampedMaxChars
            ? rawBody
            : string.Concat(rawBody.AsSpan(0, clampedMaxChars), $"\n\n...[truncated: exceeded {clampedMaxChars:N0} chars]");

        return new KnowledgeItemResult(
            Found: true,
            Id: doc.Id,
            Kind: doc.Kind,
            Title: doc.Title,
            SourceUrl: doc.SourceUrl,
            PublishedAt: KnowledgeRepository.FormatUtc(doc.PublishedAt),
            Tags: doc.Tags,
            BodyMd: bodyMd,
            Headings: headings,
            LinkedIds: links.Count > 0 ? links : null,
            Message: message);
    }

    [McpServerTool(Name = "get_recent", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("List recently collected tech radar items, releases, skills, or notes in reverse chronological order with estTokens and headings preview (no full body). Pass detail='compact' for minimal rows.")]
    public async Task<IReadOnlyList<KnowledgeSummary>> GetRecent(
        [Description("Optional filter: trend | hn | release | skill | note")] string? kind = null,
        [Description("Lookback window in days (default 7)")] int since_days = 7,
        [Description("Max results to return (default 10, max 10)")] int limit = 10,
        [Description("Optional detail level: standard (default) | compact (120-char summary, omits headings & tags)")] string detail = "standard",
        CancellationToken ct = default)
    {
        var validatedKind = KnowledgeRepository.NormalizeAndValidateKind(kind);
        var isCompact = ParseCompactDetail(detail);
        var clampedDays = Math.Max(1, since_days);
        var clampedLimit = Math.Clamp(limit, 1, 10);

        IReadOnlyList<KnowledgeSummary> results;
        if (cache is null)
        {
            results = await repository.GetRecentAsync(validatedKind, clampedDays, clampedLimit, ct);
        }
        else
        {
            var cacheKey = $"recent:{validatedKind ?? "*"}|{clampedDays}|{clampedLimit}";
            results = await cache.GetOrAddAsync(cacheKey, token => repository.GetRecentAsync(validatedKind, clampedDays, clampedLimit, token), ct);
        }

        return isCompact ? ProjectCompact(results) : results;
    }

    [McpServerTool(Name = "get_architecture_note", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Hybrid search scoped strictly to personal architecture decisions (ADRs) and troubleshooting notes (kind='note'). Pass detail='compact' for minimal rows. Supports English and Korean queries.")]
    public async Task<IReadOnlyList<KnowledgeSummary>> GetArchitectureNote(
        [Description("Architecture topic or keyword (leave empty to list recent notes)")] string topic,
        [Description("Max results to return (default 5, max 10)")] int limit = 5,
        [Description("Optional detail level: standard (default) | compact (120-char summary, omits headings & tags)")] string detail = "standard",
        CancellationToken ct = default)
    {
        var isCompact = ParseCompactDetail(detail);
        var clamped = Math.Clamp(limit, 1, 10);

        IReadOnlyList<KnowledgeSummary> results;
        if (cache is null)
        {
            results = await ExecuteArchitectureNoteAsync(topic, clamped, ct);
        }
        else
        {
            var cacheKey = $"arch:{TextFormatting.CollapseWhitespace(topic).ToLowerInvariant()}|{clamped}|{(embeddingProvider is not null && repository.VectorEnabled ? 1 : 0)}";
            results = await cache.GetOrAddAsync(cacheKey, token => ExecuteArchitectureNoteAsync(topic, clamped, token), ct);
        }

        return isCompact ? ProjectCompact(results) : results;
    }

    private static bool ParseCompactDetail(string? detail)
    {
        if (string.IsNullOrWhiteSpace(detail) || string.Equals(detail.Trim(), "standard", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.Equals(detail.Trim(), "compact", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        throw new ArgumentException($"Invalid detail '{detail}'. Expected 'standard' or 'compact'.", nameof(detail));
    }

    private static IReadOnlyList<KnowledgeSummary> ProjectCompact(IReadOnlyList<KnowledgeSummary> items)
    {
        if (items.Count == 0)
        {
            return items;
        }

        var compact = new KnowledgeSummary[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            compact[i] = item with
            {
                OneLineSummary = TextFormatting.NormalizeSummary(item.OneLineSummary, item.Title, CompactSummaryMaxLength),
                Tags = string.Empty,
                Headings = null
            };
        }

        return compact;
    }

    private Task<IReadOnlyList<KnowledgeSummary>> ExecuteArchitectureNoteAsync(string topic, int clamped, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(topic))
        {
            return repository.GetRecentAsync(kind: "note", sinceDays: 3650, limit: clamped, ct: ct);
        }

        if (embeddingProvider is not null && repository.VectorEnabled)
        {
            return repository.SearchHybridAsync(
                topic,
                token => embeddingProvider.EmbedQueryAsync(topic, token),
                kind: "note",
                limit: clamped,
                ct: ct);
        }

        return repository.SearchAsync(topic, kind: "note", limit: clamped, ct: ct);
    }

    [McpServerTool(Name = "add_note", Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Persist a long-form markdown ADR or troubleshooting note (kind='note') with a deterministic slug ID and update its local vector index. Supports [[id]] wikilinks.")]
    public async Task<AddedNoteResult> AddNote(
        [Description("Note title (used to generate deterministic note:<slug> ID)")] string title,
        [Description("Markdown body content (supports ##/### headings and [[id]] wikilinks)")] string body_md,
        [Description("Optional comma-separated tags (e.g. adr,sqlite,dotnet)")] string? tags = null,
        CancellationToken ct = default)
    {
        var strippedTitle = ContentSecurityGuard.StripPrivateAndContextTags(title);
        var strippedBody = ContentSecurityGuard.StripPrivateAndContextTags(body_md);

        var normalizedTitle = TextFormatting.CollapseWhitespace(strippedTitle);
        if (string.IsNullOrEmpty(normalizedTitle) || ContentSecurityGuard.IsOnlyRedactedPlaceholder(normalizedTitle))
        {
            throw new ArgumentException("Title must not be empty or purely <private>.", nameof(title));
        }

        if (string.IsNullOrWhiteSpace(strippedBody) || ContentSecurityGuard.IsOnlyRedactedPlaceholder(strippedBody))
        {
            throw new ArgumentException("Note body must not be empty or purely <private>.", nameof(body_md));
        }

        var noteThreat = ContentSecurityGuard.DetectNoteWriteThreat(normalizedTitle)
            ?? ContentSecurityGuard.DetectNoteWriteThreat(strippedBody);
        if (noteThreat is not null)
        {
            throw new ArgumentException(
                $"Note rejected by security guard ({noteThreat}). Remove secrets or invisible BiDi control characters before saving.",
                nameof(body_md));
        }

        var now = DateTimeOffset.UtcNow;
        var id = $"note:{TextFormatting.Slugify(normalizedTitle)}";
        var normalizedTags = string.IsNullOrWhiteSpace(tags) ? "note,adr" : TextFormatting.CollapseWhitespace(tags);
        var summary = TextFormatting.ExtractSummaryFromMarkdown(strippedBody, normalizedTitle);

        var doc = new KnowledgeDocument(
            Id: id,
            Kind: "note",
            Title: normalizedTitle,
            SourceUrl: null,
            PublishedAt: now,
            OneLineSummary: summary,
            Tags: normalizedTags,
            BodyMd: strippedBody,
            CollectedAt: now);

        await repository.UpsertAsync(doc, ct);

        if (embeddingProvider is not null && repository.VectorEnabled)
        {
            var embeddingText = LocalOnnxEmbeddingProvider.BuildDocumentEmbeddingText(doc);
            var vec = await embeddingProvider.EmbedPassageAsync(embeddingText, ct);
            await repository.UpsertVectorAsync(id, vec, ct);
        }

        return new AddedNoteResult(
            Id: id,
            Title: normalizedTitle,
            PublishedAt: KnowledgeRepository.FormatUtc(now),
            OneLineSummary: summary,
            Tags: normalizedTags);
    }
}
