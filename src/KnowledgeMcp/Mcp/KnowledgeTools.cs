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
    string? Message = null,
    IReadOnlyList<string>? Backlinks = null,
    IReadOnlyList<KnowledgeItemResult>? Items = null);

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
    public const int MaxBatchIds = 10;

    [McpServerTool(Name = "search_tech_radar", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Hybrid Dual-FTS5 + SIMD vector (RRF) search over the local knowledge DB. Returns compact IDs, <=240-char summaries, estTokens, and headings preview (no full body). Pass queries[] (up to 5) to fuse multiple search angles in one round-trip, or detail='compact' for minimal rows. Use get_item(id|ids, section?, query?) for needed items.")]
    public async Task<IReadOnlyList<KnowledgeSummary>> SearchTechRadar(
        [Description("Search keywords or semantic query (English, Korean, or package/symbol names; may be empty when queries is passed)")] string query = "",
        [Description("Optional filter: trend | hn | release | skill | note")] string? kind = null,
        [Description("Max results to return (default 5, max 10)")] int limit = 5,
        [Description("Optional detail level: standard (default) | compact (120-char summary, omits headings & tags)")] string detail = "standard",
        [Description("Optional array of up to 5 queries fused via RRF in a single round-trip")] string[]? queries = null,
        CancellationToken ct = default)
    {
        var validatedKind = KnowledgeRepository.NormalizeAndValidateKind(kind);
        var isCompact = ParseCompactDetail(detail);
        var clamped = Math.Clamp(limit, 1, 10);

        var cleanedQueries = NormalizeQueries(query, queries);
        if (cleanedQueries.Length == 0)
        {
            return [];
        }

        IReadOnlyList<KnowledgeSummary> results;
        var cacheHit = false;
        if (cache is null)
        {
            results = cleanedQueries.Length == 1
                ? await ExecuteSearchAsync(cleanedQueries[0], validatedKind, clamped, ct)
                : await ExecuteMultiSearchAsync(cleanedQueries, validatedKind, clamped, ct);
        }
        else
        {
            var vecFlag = embeddingProvider is not null && repository.VectorEnabled ? 1 : 0;
            var cacheKey = cleanedQueries.Length == 1
                ? $"search:{cleanedQueries[0].ToLowerInvariant()}|{validatedKind ?? "*"}|{clamped}|{vecFlag}"
                : $"msearch:{string.Join('\u001F', cleanedQueries.Select(static q => q.ToLowerInvariant()))}|{validatedKind ?? "*"}|{clamped}|{vecFlag}";
            var missesBefore = cache.GetStats().Misses;
            results = await cache.GetOrAddAsync(
                cacheKey,
                token => cleanedQueries.Length == 1
                    ? ExecuteSearchAsync(cleanedQueries[0], validatedKind, clamped, token)
                    : ExecuteMultiSearchAsync(cleanedQueries, validatedKind, clamped, token),
                ct,
                repository.GetDocWriteGenerationFast);
            cacheHit = cache.GetStats().Misses == missesBefore;
        }

        return isCompact ? ProjectCompact(results, cacheHit ? null : cache) : results;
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

    private Task<IReadOnlyList<KnowledgeSummary>> ExecuteMultiSearchAsync(
        string[] queries,
        string? validatedKind,
        int clamped,
        CancellationToken ct)
    {
        Func<string, CancellationToken, Task<float[]>>? embedFn = embeddingProvider is not null && repository.VectorEnabled
            ? (q, token) => embeddingProvider.EmbedQueryAsync(q, token)
            : null;
        return repository.SearchMultiQueryAsync(queries, embedFn, validatedKind, clamped, ct);
    }

    [McpServerTool(Name = "get_item", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Fetch markdown body (capped at max_chars, default 32,000), headings TOC, outgoing [[wikilink]] linkedIds, incoming backlinks, tags, and source URL for one document (id) or up to 10 documents in one round-trip (comma-separated ids). Supports section, query focus excerpts, and 1-based from_line/line_count slicing.")]
    public async Task<KnowledgeItemResult> GetItem(
        [Description("Document ID (e.g. hn:123456, gh:owner/repo, rel:owner/repo@v1.0, note:slug; omit when passing ids)")] string id = "",
        [Description("Optional markdown heading (##/###) to extract (e.g. 'Breaking Changes'). Omit for full body.")] string? section = null,
        [Description("Optional body char budget clamped to [500, 32000] (default 32000)")] int max_chars = MaxItemBodyLength,
        [Description("Optional focus query to extract only matching heading-aware excerpts within max_chars (Context-Mode style token reduction)")] string? query = null,
        [Description("Optional comma- or newline-separated list of up to 10 document IDs to fetch in one round-trip sharing max_chars")] string? ids = null,
        [Description("Optional 1-based start line for line-range slicing")] int? from_line = null,
        [Description("Optional number of lines to return when slicing by line range")] int? line_count = null,
        CancellationToken ct = default)
    {
        var clampedMaxChars = Math.Clamp(max_chars, MinItemBodyLength, MaxItemBodyLength);

        if (!string.IsNullOrWhiteSpace(ids))
        {
            var parsedIds = ParseBatchIds(ids, out var truncatedCount);
            if (parsedIds.Length > 0)
            {
                return await GetItemsBatchAsync(parsedIds, truncatedCount, section, clampedMaxChars, query, from_line, line_count, ct);
            }

            if (string.IsNullOrWhiteSpace(id))
            {
                return new KnowledgeItemResult(Found: false, Id: "batch", Message: "No valid IDs provided in 'ids'.");
            }
        }

        var trimmedId = id?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(trimmedId))
        {
            return new KnowledgeItemResult(Found: false, Id: string.Empty, Message: "Provide either 'id' or comma-separated 'ids'.");
        }

        if (cache is null)
        {
            return await LoadSingleItemAsync(trimmedId, section, clampedMaxChars, query, from_line, line_count, ct);
        }

        var normFrom = from_line.HasValue ? Math.Clamp(from_line.Value, 1, 1_000_000).ToString() : (line_count.HasValue ? "1" : "");
        var normCount = (from_line.HasValue || line_count.HasValue) ? Math.Clamp(line_count ?? 120, 1, 2000).ToString() : "";
        var cacheKey = $"item:{trimmedId}|{section?.Trim().ToLowerInvariant() ?? ""}|{clampedMaxChars}|{TextFormatting.CollapseWhitespace(query).ToLowerInvariant()}|{normFrom}|{normCount}";
        return await cache.GetOrAddAsync(
            cacheKey,
            token => LoadSingleItemAsync(trimmedId, section, clampedMaxChars, query, from_line, line_count, token),
            ct,
            repository.GetDocWriteGenerationFast);
    }

    private async Task<KnowledgeItemResult> LoadSingleItemAsync(
        string id,
        string? section,
        int clampedMaxChars,
        string? query,
        int? fromLine,
        int? lineCount,
        CancellationToken ct)
    {
        var doc = await repository.GetByIdAsync(id, ct);
        if (doc is null)
        {
            return new KnowledgeItemResult(Found: false, Id: id, Message: $"Not found: {id}");
        }

        var backlinks = await repository.GetBacklinksAsync(doc.Id, limit: 20, ct);
        return BuildItemResult(doc, backlinks, section, clampedMaxChars, query, fromLine, lineCount, cache);
    }

    private static string[] ParseBatchIds(string rawIds, out int truncatedCount)
    {
        var allDistinct = rawIds
            .Split([',', '\n', '\r', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        if (allDistinct.Length > MaxBatchIds)
        {
            truncatedCount = allDistinct.Length - MaxBatchIds;
            return allDistinct[..MaxBatchIds];
        }

        truncatedCount = 0;
        return allDistinct;
    }

    private async Task<KnowledgeItemResult> GetItemsBatchAsync(
        string[] parsedIds,
        int truncatedCount,
        string? section,
        int totalMaxChars,
        string? query,
        int? fromLine,
        int? lineCount,
        CancellationToken ct)
    {
        var foundMap = await repository.GetByIdsAsync(parsedIds, ct);
        var foundCount = foundMap.Count;
        var foundIds = foundCount > 0 ? foundMap.Keys.ToArray() : [];
        var backlinksMap = foundIds.Length > 0
            ? await repository.GetBacklinksBatchAsync(foundIds, limitPerDoc: 20, ct)
            : new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);

        var perItemBudget = Math.Max(MinItemBodyLength, totalMaxChars / Math.Max(1, foundCount));
        var items = new List<KnowledgeItemResult>(parsedIds.Length);

        foreach (var reqId in parsedIds)
        {
            if (foundMap.TryGetValue(reqId, out var doc))
            {
                var backlinks = backlinksMap.TryGetValue(doc.Id, out var bl) ? bl : [];
                items.Add(BuildItemResult(doc, backlinks, section, perItemBudget, query, fromLine, lineCount, cache));
            }
            else
            {
                items.Add(new KnowledgeItemResult(Found: false, Id: reqId, Message: $"Not found: {reqId}"));
            }
        }

        var truncNote = truncatedCount > 0 ? $" ({truncatedCount} extra IDs omitted; max {MaxBatchIds})" : "";
        return new KnowledgeItemResult(
            Found: foundCount > 0,
            Id: "batch",
            Message: $"Batch fetched {foundCount}/{parsedIds.Length} documents (per-doc budget {perItemBudget:N0} chars){truncNote}.",
            Items: items);
    }

    private static KnowledgeItemResult BuildItemResult(
        KnowledgeDocument doc,
        IReadOnlyList<string> backlinks,
        string? section,
        int clampedMaxChars,
        string? query,
        int? fromLine,
        int? lineCount,
        ReadCache? readCache)
    {
        var (headings, links) = TextFormatting.ExtractHeadingsAndWikiLinks(doc.BodyMd);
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

        var lineRangeOutOfBounds = false;
        if (rawBody is not null && (fromLine.HasValue || lineCount.HasValue))
        {
            var start = Math.Clamp(fromLine ?? 1, 1, 1_000_000);
            var count = Math.Clamp(lineCount ?? 120, 1, 2000);
            var sliced = TextFormatting.SliceLines(rawBody, start, count);
            if (sliced is not null)
            {
                rawBody = sliced;
            }
            else
            {
                rawBody = string.Empty;
                lineRangeOutOfBounds = true;
                message = $"Requested line range ({start}, {count}) is beyond document length.";
            }
        }

        if (!lineRangeOutOfBounds && rawBody is not null && !string.IsNullOrWhiteSpace(query))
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

        var bodyMd = TextFormatting.TruncateWithBanner(rawBody, clampedMaxChars);

        if (bodyMd is not null && doc.BodyMd.Length > bodyMd.Length)
        {
            readCache?.RecordCharsSaved(doc.BodyMd.Length - bodyMd.Length);
        }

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
            Message: message,
            Backlinks: backlinks.Count > 0 ? backlinks : null);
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
        var clampedDays = Math.Clamp(since_days, 1, 36_500);
        var clampedLimit = Math.Clamp(limit, 1, 10);

        IReadOnlyList<KnowledgeSummary> results;
        var cacheHit = false;
        if (cache is null)
        {
            results = await repository.GetRecentAsync(validatedKind, clampedDays, clampedLimit, ct);
        }
        else
        {
            var cacheKey = $"recent:{validatedKind ?? "*"}|{clampedDays}|{clampedLimit}";
            var missesBefore = cache.GetStats().Misses;
            results = await cache.GetOrAddAsync(
                cacheKey,
                token => repository.GetRecentAsync(validatedKind, clampedDays, clampedLimit, token),
                ct,
                repository.GetDocWriteGenerationFast);
            cacheHit = cache.GetStats().Misses == missesBefore;
        }

        return isCompact ? ProjectCompact(results, cacheHit ? null : cache) : results;
    }

    [McpServerTool(Name = "get_architecture_note", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Hybrid search scoped strictly to personal architecture decisions (ADRs) and troubleshooting notes (kind='note'). Pass detail='compact' for minimal rows. Supports English and Korean queries.")]
    public async Task<IReadOnlyList<KnowledgeSummary>> GetArchitectureNote(
        [Description("Architecture topic or keyword (leave empty to list recent notes)")] string topic = "",
        [Description("Max results to return (default 5, max 10)")] int limit = 5,
        [Description("Optional detail level: standard (default) | compact (120-char summary, omits headings & tags)")] string detail = "standard",
        CancellationToken ct = default)
    {
        var isCompact = ParseCompactDetail(detail);
        var clamped = Math.Clamp(limit, 1, 10);
        var normTopic = TextFormatting.CollapseWhitespace(topic);

        IReadOnlyList<KnowledgeSummary> results;
        var cacheHit = false;
        if (cache is null)
        {
            results = await ExecuteArchitectureNoteAsync(normTopic, clamped, ct);
        }
        else
        {
            var cacheKey = $"arch:{normTopic.ToLowerInvariant()}|{clamped}|{(embeddingProvider is not null && repository.VectorEnabled ? 1 : 0)}";
            var missesBefore = cache.GetStats().Misses;
            results = await cache.GetOrAddAsync(
                cacheKey,
                token => ExecuteArchitectureNoteAsync(normTopic, clamped, token),
                ct,
                repository.GetDocWriteGenerationFast);
            cacheHit = cache.GetStats().Misses == missesBefore;
        }

        return isCompact ? ProjectCompact(results, cacheHit ? null : cache) : results;
    }

    internal static string[] NormalizeQueries(string? primaryQuery, string[]? extraQueries)
    {
        var list = new List<string>(5);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!string.IsNullOrWhiteSpace(primaryQuery))
        {
            var q = TextFormatting.CollapseWhitespace(primaryQuery);
            if (!string.IsNullOrEmpty(q) && seen.Add(q))
            {
                list.Add(q);
            }
        }

        if (extraQueries is { Length: > 0 })
        {
            foreach (var raw in extraQueries)
            {
                if (list.Count >= 5)
                {
                    break;
                }

                var q = TextFormatting.CollapseWhitespace(raw);
                if (!string.IsNullOrEmpty(q) && seen.Add(q))
                {
                    list.Add(q);
                }
            }
        }

        return [.. list];
    }

    internal static bool ParseCompactDetail(string? detail)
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

    private static IReadOnlyList<KnowledgeSummary> ProjectCompact(IReadOnlyList<KnowledgeSummary> items, ReadCache? readCache)
    {
        if (items.Count == 0)
        {
            return items;
        }

        long saved = 0;
        var compact = new KnowledgeSummary[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var shortSummary = TextFormatting.NormalizeSummary(item.OneLineSummary, item.Title, CompactSummaryMaxLength);
            saved += Math.Max(0, item.OneLineSummary.Length - shortSummary.Length) + item.Tags.Length;
            if (item.Headings is { Count: > 0 })
            {
                foreach (var h in item.Headings)
                {
                    saved += h.Length + 3;
                }
            }

            compact[i] = item with
            {
                OneLineSummary = shortSummary,
                Tags = string.Empty,
                Headings = null
            };
        }

        readCache?.RecordCharsSaved(saved);
        return compact;
    }

    private Task<IReadOnlyList<KnowledgeSummary>> ExecuteArchitectureNoteAsync(string normTopic, int clamped, CancellationToken ct)
        => string.IsNullOrWhiteSpace(normTopic)
            ? repository.GetRecentAsync(kind: "note", sinceDays: 3650, limit: clamped, ct: ct)
            : ExecuteSearchAsync(normTopic, validatedKind: "note", clamped, ct);

    [McpServerTool(Name = "add_note", Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("Persist a long-form markdown ADR or troubleshooting note (kind='note') with a deterministic slug ID and update its local vector and backlink index. Supports [[id]] wikilinks.")]
    public async Task<AddedNoteResult> AddNote(
        [Description("Note title (used to generate deterministic note:<slug> ID)")] string title,
        [Description("Markdown body content (supports ##/### headings and [[id]] wikilinks)")] string body_md,
        [Description("Optional comma-separated tags (e.g. adr,sqlite,dotnet)")] string? tags = null,
        CancellationToken ct = default)
    {
        var strippedTitle = ContentSecurityGuard.StripPrivateAndContextTags(title);
        var strippedBody = ContentSecurityGuard.StripPrivateAndContextTags(body_md);
        var strippedTags = ContentSecurityGuard.StripPrivateAndContextTags(tags);

        var normalizedTitle = TextFormatting.CollapseWhitespace(strippedTitle);
        if (string.IsNullOrEmpty(normalizedTitle) || ContentSecurityGuard.IsOnlyRedactedPlaceholder(normalizedTitle))
        {
            throw new ArgumentException("Title must not be empty or purely <private>.", nameof(title));
        }

        if (normalizedTitle.Length > 300)
        {
            throw new ArgumentException("Title exceeds maximum length of 300 characters.", nameof(title));
        }

        if (string.IsNullOrWhiteSpace(strippedBody) || ContentSecurityGuard.IsOnlyRedactedPlaceholder(strippedBody))
        {
            throw new ArgumentException("Note body must not be empty or purely <private>.", nameof(body_md));
        }

        if (strippedBody.Length > 512_000)
        {
            throw new ArgumentException("Note body exceeds maximum length of 512,000 characters.", nameof(body_md));
        }

        var titleThreat = ContentSecurityGuard.DetectNoteWriteThreat(normalizedTitle);
        if (titleThreat is not null)
        {
            throw new ArgumentException(
                $"Note title rejected by security guard ({titleThreat}). Remove secrets or invisible BiDi control characters before saving.",
                nameof(title));
        }

        var bodyThreat = ContentSecurityGuard.DetectNoteWriteThreat(strippedBody);
        if (bodyThreat is not null)
        {
            throw new ArgumentException(
                $"Note body rejected by security guard ({bodyThreat}). Remove secrets or invisible BiDi control characters before saving.",
                nameof(body_md));
        }

        var normalizedTags = string.IsNullOrWhiteSpace(strippedTags) ? "note,adr" : TextFormatting.CollapseWhitespace(strippedTags);
        if (normalizedTags.Length > 500)
        {
            throw new ArgumentException("Tags exceed maximum length of 500 characters.", nameof(tags));
        }

        var tagsThreat = ContentSecurityGuard.DetectNoteWriteThreat(normalizedTags);
        if (tagsThreat is not null)
        {
            throw new ArgumentException(
                $"Note tags rejected by security guard ({tagsThreat}). Remove secrets or invisible BiDi control characters before saving.",
                nameof(tags));
        }

        var now = DateTimeOffset.UtcNow;
        var id = $"note:{TextFormatting.Slugify(normalizedTitle)}";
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

        float[]? vec = null;
        if (embeddingProvider is not null && repository.VectorEnabled)
        {
            var embeddingText = LocalOnnxEmbeddingProvider.BuildDocumentEmbeddingText(doc);
            vec = await embeddingProvider.EmbedPassageAsync(embeddingText, ct);
        }

        await repository.UpsertAsync(doc, ct);

        if (vec is not null)
        {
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
