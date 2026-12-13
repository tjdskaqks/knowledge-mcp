using System.ComponentModel;
using KnowledgeMcp.Embeddings;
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

    [McpServerTool(Name = "search_tech_radar", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Hybrid FTS5 + sqlite-vec (RRF) search over the local knowledge DB. Returns compact IDs, <=240-char summaries, estTokens, and section headings preview (no full body). Use get_item(id, section?) only for needed items. Supports English, Korean, and code queries.")]
    public async Task<IReadOnlyList<KnowledgeSummary>> SearchTechRadar(
        [Description("Search keywords or semantic query (English, Korean, or package/symbol names)")] string query,
        [Description("Optional filter: trend | hn | release | skill | note")] string? kind = null,
        [Description("Max results to return (default 5, max 10)")] int limit = 5,
        CancellationToken ct = default)
    {
        var validatedKind = KnowledgeRepository.NormalizeAndValidateKind(kind);
        var clamped = Math.Clamp(limit, 1, 10);

        if (cache is null)
        {
            return await ExecuteSearchAsync(query, validatedKind, clamped, ct);
        }

        var cacheKey = $"search:{TextFormatting.CollapseWhitespace(query).ToLowerInvariant()}|{validatedKind ?? "*"}|{clamped}|{(embeddingProvider is not null && repository.VectorEnabled ? 1 : 0)}";
        return await cache.GetOrAddAsync(cacheKey, token => ExecuteSearchAsync(query, validatedKind, clamped, token), ct);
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
    [Description("Fetch markdown body (capped at 32,000 chars), headings TOC, [[wikilink]] references, tags, and source URL for a document ID. Pass section to extract only a specific ##/### section and save tokens.")]
    public async Task<KnowledgeItemResult> GetItem(
        [Description("Document ID (e.g. hn:123456, gh:owner/repo, rel:owner/repo@v1.0, note:slug)")] string id,
        [Description("Optional markdown heading (##/###) to extract (e.g. 'Breaking Changes'). Omit for full body.")] string? section = null,
        CancellationToken ct = default)
    {
        var doc = await repository.GetByIdAsync(id, ct);
        if (doc is null)
        {
            return new KnowledgeItemResult(Found: false, Id: id, Message: $"Not found: {id}");
        }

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

        var bodyMd = rawBody is null || rawBody.Length <= MaxItemBodyLength
            ? rawBody
            : string.Concat(rawBody.AsSpan(0, MaxItemBodyLength), "\n\n...[truncated: exceeded 32,000 chars]");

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
    [Description("List recently collected tech radar items, releases, skills, or notes in reverse chronological order with estTokens and headings preview (no full body).")]
    public Task<IReadOnlyList<KnowledgeSummary>> GetRecent(
        [Description("Optional filter: trend | hn | release | skill | note")] string? kind = null,
        [Description("Lookback window in days (default 7)")] int since_days = 7,
        [Description("Max results to return (default 10, max 10)")] int limit = 10,
        CancellationToken ct = default)
    {
        var validatedKind = KnowledgeRepository.NormalizeAndValidateKind(kind);
        var clampedDays = Math.Max(1, since_days);
        var clampedLimit = Math.Clamp(limit, 1, 10);
        if (cache is null)
        {
            return repository.GetRecentAsync(validatedKind, clampedDays, clampedLimit, ct);
        }

        var cacheKey = $"recent:{validatedKind ?? "*"}|{clampedDays}|{clampedLimit}";
        return cache.GetOrAddAsync(cacheKey, token => repository.GetRecentAsync(validatedKind, clampedDays, clampedLimit, token), ct);
    }

    [McpServerTool(Name = "get_architecture_note", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Hybrid search scoped strictly to personal architecture decisions (ADRs) and troubleshooting notes (kind='note'). Supports English and Korean queries.")]
    public async Task<IReadOnlyList<KnowledgeSummary>> GetArchitectureNote(
        [Description("Architecture topic or keyword (leave empty to list recent notes)")] string topic,
        [Description("Max results to return (default 5, max 10)")] int limit = 5,
        CancellationToken ct = default)
    {
        var clamped = Math.Clamp(limit, 1, 10);
        if (cache is null)
        {
            return await ExecuteArchitectureNoteAsync(topic, clamped, ct);
        }

        var cacheKey = $"arch:{TextFormatting.CollapseWhitespace(topic).ToLowerInvariant()}|{clamped}|{(embeddingProvider is not null && repository.VectorEnabled ? 1 : 0)}";
        return await cache.GetOrAddAsync(cacheKey, token => ExecuteArchitectureNoteAsync(topic, clamped, token), ct);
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
        var normalizedTitle = TextFormatting.CollapseWhitespace(title);
        if (string.IsNullOrEmpty(normalizedTitle))
        {
            throw new ArgumentException("Title must not be empty.", nameof(title));
        }

        var now = DateTimeOffset.UtcNow;
        var id = $"note:{TextFormatting.Slugify(normalizedTitle)}";
        var normalizedTags = string.IsNullOrWhiteSpace(tags) ? "note,adr" : TextFormatting.CollapseWhitespace(tags);
        var summary = TextFormatting.ExtractSummaryFromMarkdown(body_md, normalizedTitle);

        var doc = new KnowledgeDocument(
            Id: id,
            Kind: "note",
            Title: normalizedTitle,
            SourceUrl: null,
            PublishedAt: now,
            OneLineSummary: summary,
            Tags: normalizedTags,
            BodyMd: body_md,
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
