using System.ComponentModel;
using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Storage;
using ModelContextProtocol.Server;

namespace KnowledgeMcp.Mcp;

[McpServerToolType]
public sealed class MemoryTools(
    MemoryRepository repository,
    IEmbeddingProvider? embeddingProvider = null,
    ReadCache? cache = null)
{
    public const int DefaultContextMaxChars = 8_000;
    public const int MinContextMaxChars = 1_000;
    public const int MaxContextMaxChars = 32_000;
    public const int CompactFactMaxLength = 140;

    [McpServerTool(Name = "remember", Destructive = false, OpenWorld = false)]
    [Description("Store a concise atomic memory (<=500 chars) shared across Antigravity, Claude Code, Codex CLI, and Gemini CLI. Automatically merges near-duplicate vectors, returns conflict hints for related entries, supports deterministic O(1) slot overwrite (slot='active-goal'), and tracks related_files for stale-code detection. Use add_note for long markdown docs.")]
    public async Task<RememberResult> Remember(
        [Description("Concise atomic fact, decision, gotcha, handoff, or checkpoint (1-3 sentences; >500 chars are deterministically split into a <=500-char summary + auto-linked detail note without silent loss)")] string fact,
        [Description("Category: preference | decision | gotcha | handoff | todo | checkpoint")] string category,
        [Description("Project slug (omit for 'global' user preferences/rules)")] string? project = null,
        [Description("Optional: existing memory ID to replace atomically (e.g. mem:abc123def456)")] string? supersede_id = null,
        [Description("Optional: TTL in days. Defaults: checkpoint=7, handoff/todo=14, others permanent. Pass 0 for permanent.")] int? ttl_days = null,
        [Description("Optional: deterministic overwrite slot name (e.g. 'active-goal' -> mem:{project}:{category}:{slot})")] string? slot = null,
        [Description("Optional: comma-separated file paths linked to this memory for automatic isStale detection when code changes")] string? related_files = null,
        CancellationToken ct = default)
    {
        var (summaryFact, _, _, _) = MemoryRepository.NormalizeAndSplitFact(fact);
        var normalizedCategory = MemoryRepository.NormalizeAndValidateCategory(category);
        var normalizedProject = MemoryRepository.NormalizeProject(project);

        ReadOnlyMemory<float>? embedding = null;
        if (embeddingProvider is not null && repository.VectorEnabled)
        {
            embedding = await embeddingProvider.EmbedPassageAsync(
                LocalOnnxEmbeddingProvider.BuildMemoryEmbeddingText(normalizedProject, normalizedCategory, summaryFact),
                ct);
        }

        return await repository.RememberAsync(
            fact: fact,
            category: normalizedCategory,
            project: normalizedProject,
            embedding: embedding,
            supersedeId: supersede_id,
            ttlDays: ttl_days,
            slot: slot,
            relatedFiles: related_files,
            ct: ct,
            alreadyValidated: false);
    }

    [McpServerTool(Name = "recall", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Hybrid Dual-FTS5 + SIMD vector (RRF) search over shared agent_memories with category-aware recency & stale penalty, OR Layer-2 chronological timeline when around_id is an ID or 'auto' (1-hop query->timeline). Supports multi-query queries[] (up to 5), file/date_start/date_end filters, detail='compact', and include_history=true.")]
    public async Task<IReadOnlyList<MemoryItem>> Recall(
        [Description("Search keywords or semantic query (English, Korean, or code terms; may be empty when around_id, file, or date filter is set)")] string query = "",
        [Description("Optional project slug (returns project + global; omit or pass '*' for all projects)")] string? project = null,
        [Description("Optional filter: preference | decision | gotcha | handoff | todo | checkpoint")] string? category = null,
        [Description("Max results to return (default 5, max 10)")] int limit = 5,
        [Description("Optional: set true to include archived/superseded bitemporal history entries")] bool include_history = false,
        [Description("Optional: Layer-2 chronological timeline anchor memory ID (e.g. mem:abc123def456) or 'auto' to resolve top query hit and return its surrounding timeline in one round-trip")] string? around_id = null,
        [Description("Optional array of up to 5 queries fused via RRF in a single round-trip")] string[]? queries = null,
        [Description("Optional file path/basename filter matched against related_files")] string? file = null,
        [Description("Optional lower date/timestamp bound (e.g. 2026-12-01)")] string? date_start = null,
        [Description("Optional upper date/timestamp bound (e.g. 2026-12-31)")] string? date_end = null,
        [Description("Optional detail level: standard (default) | compact (140-char fact, omits relatedFiles/expiresAt)")] string detail = "standard",
        [Description("Optional ISO-8601 point-in-time query (returns memories valid at that timestamp based on valid_from/valid_to)")] string? as_of = null,
        CancellationToken ct = default)
    {
        var clamped = Math.Clamp(limit, 1, 10);
        var isCompact = KnowledgeTools.ParseCompactDetail(detail);
        var normalizedAroundId = string.IsNullOrWhiteSpace(around_id) ? null : around_id.Trim();

        if (!string.IsNullOrWhiteSpace(as_of))
        {
            var asOfItems = await repository.RecallAsOfAsync(
                as_of.Trim(),
                query,
                project,
                category,
                clamped,
                ct);
            return isCompact ? ProjectCompactMemories(asOfItems, null) : asOfItems;
        }
        var isAutoTimeline = string.Equals(normalizedAroundId, "auto", StringComparison.OrdinalIgnoreCase);
        var cleanedQueries = KnowledgeTools.NormalizeQueries(query, queries);

        IReadOnlyList<MemoryItem> raw;
        var cacheHit = false;
        if (cache is null)
        {
            raw = await ExecuteRecallPipelineAsync(
                cleanedQueries,
                project,
                category,
                clamped,
                include_history,
                normalizedAroundId,
                isAutoTimeline,
                file,
                date_start,
                date_end,
                ct);
        }
        else
        {
            var vecFlag = embeddingProvider is not null && repository.VectorEnabled ? 1 : 0;
            var qPart = string.Join('\u001F', cleanedQueries.Select(static q => q.ToLowerInvariant()));
            var normProjKey = string.IsNullOrWhiteSpace(project) || project.Trim() == "*"
                ? "*"
                : MemoryRepository.NormalizeProject(project);
            var normFileKey = string.IsNullOrWhiteSpace(file) ? "" : file.Trim().Replace('\\', '/').ToLowerInvariant();
            var filterPart = $"{normProjKey}|{category?.Trim().ToLowerInvariant() ?? "*"}|{clamped}|{(include_history ? 1 : 0)}|{normFileKey}|{date_start?.Trim() ?? ""}|{date_end?.Trim() ?? ""}";
            var cacheKey = normalizedAroundId is not null
                ? (isAutoTimeline
                    ? $"autotimeline:{qPart}|{filterPart}|{vecFlag}"
                    : $"timeline:{normalizedAroundId}|{filterPart}")
                : $"recall:{qPart}|{filterPart}|{vecFlag}";

            var missesBefore = cache.GetStats().Misses;
            var cached = await cache.GetOrAddAsync(
                cacheKey,
                token => ExecuteRecallPipelineAsync(
                    cleanedQueries,
                    project,
                    category,
                    clamped,
                    include_history,
                    normalizedAroundId,
                    isAutoTimeline,
                    file,
                    date_start,
                    date_end,
                    token),
                ct,
                repository.GetMemWriteGenerationFast);
            cacheHit = cache.GetStats().Misses == missesBefore;
            raw = MemoryRepository.RefreshStaleAndExpiry(cached, KnowledgeRepository.FormatUtc(DateTimeOffset.UtcNow));
        }

        return isCompact ? ProjectCompactMemories(raw, cacheHit ? null : cache) : raw;
    }

    private async Task<IReadOnlyList<MemoryItem>> ExecuteRecallPipelineAsync(
        string[] cleanedQueries,
        string? project,
        string? category,
        int clamped,
        bool includeHistory,
        string? normalizedAroundId,
        bool isAutoTimeline,
        string? file,
        string? dateStart,
        string? dateEnd,
        CancellationToken ct)
    {
        if (normalizedAroundId is not null && !isAutoTimeline)
        {
            return await repository.RecallTimelineAsync(
                normalizedAroundId,
                project,
                category,
                clamped,
                includeHistory,
                file,
                dateStart,
                dateEnd,
                ct);
        }

        if (isAutoTimeline)
        {
            var topHits = await ExecuteRecallSearchAsync(cleanedQueries, project, category, clamped: 1, includeHistory, file, dateStart, dateEnd, ct);
            if (topHits.Count == 0)
            {
                return [];
            }

            return await repository.RecallTimelineAsync(
                topHits[0].Id,
                project,
                category,
                clamped,
                includeHistory,
                file,
                dateStart,
                dateEnd,
                ct);
        }

        return await ExecuteRecallSearchAsync(cleanedQueries, project, category, clamped, includeHistory, file, dateStart, dateEnd, ct);
    }

    private Task<IReadOnlyList<MemoryItem>> ExecuteRecallSearchAsync(
        string[] cleanedQueries,
        string? project,
        string? category,
        int clamped,
        bool includeHistory,
        string? file,
        string? dateStart,
        string? dateEnd,
        CancellationToken ct)
    {
        if (cleanedQueries.Length > 1)
        {
            Func<string, CancellationToken, Task<float[]>>? embedFn = embeddingProvider is not null && repository.VectorEnabled
                ? (q, token) => embeddingProvider.EmbedQueryAsync(q, token)
                : null;
            return repository.RecallMultiQueryAsync(cleanedQueries, embedFn, project, category, clamped, includeHistory, file, dateStart, dateEnd, ct);
        }

        var singleQuery = cleanedQueries.Length == 1 ? cleanedQueries[0] : string.Empty;
        if (embeddingProvider is not null && repository.VectorEnabled && !string.IsNullOrWhiteSpace(singleQuery))
        {
            return repository.RecallAsync(
                singleQuery,
                token => embeddingProvider.EmbedQueryAsync(singleQuery, token),
                project,
                category,
                clamped,
                includeHistory,
                file,
                dateStart,
                dateEnd,
                ct);
        }

        return repository.RecallAsync(singleQuery, queryEmbedding: null, project, category, clamped, includeHistory, file, dateStart, dateEnd, ct);
    }

    private static IReadOnlyList<MemoryItem> ProjectCompactMemories(IReadOnlyList<MemoryItem> items, ReadCache? readCache)
    {
        if (items.Count == 0)
        {
            return items;
        }

        long saved = 0;
        var compact = new MemoryItem[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            var shortFact = TextFormatting.NormalizeSummary(item.Fact, item.Fact, CompactFactMaxLength);
            saved += Math.Max(0, item.Fact.Length - shortFact.Length)
                + (item.RelatedFiles?.Length ?? 0)
                + (item.ExpiresAt?.Length ?? 0);
            compact[i] = item with
            {
                Fact = shortFact,
                RelatedFiles = null,
                ExpiresAt = null
            };
        }

        readCache?.RecordCharsSaved(saved);
        return compact;
    }

    [McpServerTool(Name = "get_project_context", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("One-shot session startup & post-compaction briefing: returns activeCheckpoints first, plus globalPreferences, activeHandoffsAndTodos, and projectDecisionsAndGotchas within max_chars budget.")]
    public async Task<ProjectContextResult> GetProjectContext(
        [Description("Project slug (e.g. outdoor-gonogo-pwa, knowledge-mcp)")] string project,
        [Description("Max items per section (default 5, max 10)")] int limit_per_section = 5,
        [Description("Optional response char budget clamped to [1000, 32000] (default 8000); preserves checkpoints first")] int max_chars = DefaultContextMaxChars,
        CancellationToken ct = default)
    {
        var clamped = Math.Clamp(limit_per_section, 1, 10);
        var budget = Math.Clamp(max_chars, MinContextMaxChars, MaxContextMaxChars);
        ProjectContextResult raw;
        var cacheHit = false;
        if (cache is null)
        {
            raw = await repository.GetProjectContextAsync(project, clamped, ct);
        }
        else
        {
            var normalizedProject = MemoryRepository.NormalizeProject(project);
            var cacheKey = $"context:{normalizedProject}|{clamped}";
            var missesBefore = cache.GetStats().Misses;
            var cached = await cache.GetOrAddAsync(
                cacheKey,
                token => repository.GetProjectContextAsync(project, clamped, token),
                ct,
                repository.GetMemWriteGenerationFast);
            cacheHit = cache.GetStats().Misses == missesBefore;
            raw = MemoryRepository.RefreshStaleAndExpiry(cached, KnowledgeRepository.FormatUtc(DateTimeOffset.UtcNow));
        }

        var budgeted = ApplyContextCharBudget(raw, budget);
        if (!cacheHit && !ReferenceEquals(budgeted, raw))
        {
            var rawChars = EstimateContextChars(raw);
            var keptChars = EstimateContextChars(budgeted);
            cache?.RecordCharsSaved(Math.Max(0, rawChars - keptChars));
        }

        return budgeted;
    }

    internal static ProjectContextResult ApplyContextCharBudget(ProjectContextResult ctx, int maxChars)
    {
        var remaining = Math.Max(0, maxChars - 120);
        var checkpoints = TakeWithinBudget(ctx.ActiveCheckpoints, ref remaining, keepAtLeastOne: true);
        var handoffs = TakeWithinBudget(ctx.ActiveHandoffsAndTodos, ref remaining, keepAtLeastOne: false);
        var decisions = TakeWithinBudget(ctx.ProjectDecisionsAndGotchas, ref remaining, keepAtLeastOne: false);
        var prefs = TakeWithinBudget(ctx.GlobalPreferences, ref remaining, keepAtLeastOne: false);

        if (checkpoints.Count == ctx.ActiveCheckpoints.Count
            && handoffs.Count == ctx.ActiveHandoffsAndTodos.Count
            && decisions.Count == ctx.ProjectDecisionsAndGotchas.Count
            && prefs.Count == ctx.GlobalPreferences.Count)
        {
            return ctx;
        }

        return new ProjectContextResult(ctx.Project, checkpoints, prefs, handoffs, decisions);
    }

    private static IReadOnlyList<MemoryItem> TakeWithinBudget(
        IReadOnlyList<MemoryItem> items,
        ref int remaining,
        bool keepAtLeastOne)
    {
        if (items.Count == 0)
        {
            return items;
        }

        var kept = new List<MemoryItem>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var cost = EstimateMemoryChars(items[i]);
            if (kept.Count == 0 && keepAtLeastOne)
            {
                kept.Add(items[i]);
                remaining = Math.Max(0, remaining - cost);
                continue;
            }

            if (cost > remaining)
            {
                break;
            }

            kept.Add(items[i]);
            remaining -= cost;
        }

        return kept.Count == items.Count ? items : kept;
    }

    private static int EstimateContextChars(ProjectContextResult ctx)
        => ctx.ActiveCheckpoints.Sum(EstimateMemoryChars)
            + ctx.GlobalPreferences.Sum(EstimateMemoryChars)
            + ctx.ActiveHandoffsAndTodos.Sum(EstimateMemoryChars)
            + ctx.ProjectDecisionsAndGotchas.Sum(EstimateMemoryChars);

    private static int EstimateMemoryChars(MemoryItem item)
        => 110
            + item.Id.Length
            + item.Project.Length
            + item.Category.Length
            + item.Fact.Length
            + item.UpdatedAt.Length
            + (item.ExpiresAt?.Length ?? 0)
            + (item.RelatedFiles?.Length ?? 0);

    [McpServerTool(Name = "forget", Destructive = true, Idempotent = true, OpenWorld = false)]
    [Description("Permanently delete a completed todo, checkpoint, or obsolete memory by ID (mem:...) from both SQLite and the vec0 index.")]
    public Task<ForgetResult> Forget(
        [Description("Memory ID to delete (e.g. mem:abc123def456 or mem:app:checkpoint:active-goal)")] string id,
        CancellationToken ct = default)
        => repository.ForgetAsync(id, ct);
}
