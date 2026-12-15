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
    [McpServerTool(Name = "remember", Destructive = false, OpenWorld = false)]
    [Description("Store a concise atomic memory (<=500 chars) shared across Antigravity, Claude Code, Codex CLI, and Gemini CLI. Automatically merges near-duplicate vectors, returns conflict hints for related entries, supports deterministic O(1) slot overwrite (slot='active-goal'), and tracks related_files for stale-code detection. Use add_note for long markdown docs.")]
    public async Task<RememberResult> Remember(
        [Description("Concise atomic fact, decision, gotcha, handoff, or checkpoint (1-3 sentences, max 500 chars)")] string fact,
        [Description("Category: preference | decision | gotcha | handoff | todo | checkpoint")] string category,
        [Description("Project slug (omit for 'global' user preferences/rules)")] string? project = null,
        [Description("Optional: existing memory ID to replace atomically (e.g. mem:abc123def456)")] string? supersede_id = null,
        [Description("Optional: TTL in days. Defaults: checkpoint=7, handoff/todo=14, others permanent. Pass 0 for permanent.")] int? ttl_days = null,
        [Description("Optional: deterministic overwrite slot name (e.g. 'active-goal' -> mem:{project}:{category}:{slot})")] string? slot = null,
        [Description("Optional: comma-separated file paths linked to this memory for automatic isStale detection when code changes")] string? related_files = null,
        CancellationToken ct = default)
    {
        var normalizedFact = MemoryRepository.NormalizeAndValidateFact(fact);
        var normalizedCategory = MemoryRepository.NormalizeAndValidateCategory(category);
        var normalizedProject = MemoryRepository.NormalizeProject(project);

        ReadOnlyMemory<float>? embedding = null;
        if (embeddingProvider is not null && repository.VectorEnabled)
        {
            embedding = await embeddingProvider.EmbedPassageAsync($"[{normalizedProject}/{normalizedCategory}] {normalizedFact}", ct);
        }

        return await repository.RememberAsync(
            fact: normalizedFact,
            category: normalizedCategory,
            project: normalizedProject,
            embedding: embedding,
            supersedeId: supersede_id,
            ttlDays: ttl_days,
            slot: slot,
            relatedFiles: related_files,
            ct: ct);
    }

    [McpServerTool(Name = "recall", ReadOnly = true, Idempotent = true, OpenWorld = false)]
    [Description("Hybrid FTS5 + sqlite-vec (RRF) search over shared agent_memories with category-aware recency scoring, OR Layer-2 chronological timeline around an anchor ID when around_id is passed (3-layer progressive disclosure). Returns isStale checks and supports include_history=true.")]
    public async Task<IReadOnlyList<MemoryItem>> Recall(
        [Description("Search keywords or semantic query (English, Korean, or code terms; may be empty when around_id is set)")] string query = "",
        [Description("Optional project slug (returns project + global; omit or pass '*' for all projects)")] string? project = null,
        [Description("Optional filter: preference | decision | gotcha | handoff | todo | checkpoint")] string? category = null,
        [Description("Max results to return (default 5, max 10)")] int limit = 5,
        [Description("Optional: set true to include archived/superseded bitemporal history entries")] bool include_history = false,
        [Description("Optional: Layer-2 chronological timeline anchor memory ID (e.g. mem:abc123def456) returning surrounding memories before and after")] string? around_id = null,
        CancellationToken ct = default)
    {
        var clamped = Math.Clamp(limit, 1, 10);
        var normalizedAroundId = string.IsNullOrWhiteSpace(around_id) ? null : around_id.Trim();

        if (cache is null)
        {
            return normalizedAroundId is not null
                ? await repository.RecallTimelineAsync(normalizedAroundId, project, category, clamped, include_history, ct)
                : await ExecuteRecallAsync(query, project, category, clamped, include_history, ct);
        }

        var cacheKey = normalizedAroundId is not null
            ? $"timeline:{normalizedAroundId}|{project?.Trim().ToLowerInvariant() ?? "*"}|{category?.Trim().ToLowerInvariant() ?? "*"}|{clamped}|{(include_history ? 1 : 0)}"
            : $"recall:{TextFormatting.CollapseWhitespace(query).ToLowerInvariant()}|{project?.Trim().ToLowerInvariant() ?? "*"}|{category?.Trim().ToLowerInvariant() ?? "*"}|{clamped}|{(include_history ? 1 : 0)}|{(embeddingProvider is not null && repository.VectorEnabled ? 1 : 0)}";

        var cached = await cache.GetOrAddAsync(
            cacheKey,
            token => normalizedAroundId is not null
                ? repository.RecallTimelineAsync(normalizedAroundId, project, category, clamped, include_history, token)
                : ExecuteRecallAsync(query, project, category, clamped, include_history, token),
            ct);
        return MemoryRepository.RefreshStaleFlags(cached);
    }

    private Task<IReadOnlyList<MemoryItem>> ExecuteRecallAsync(
        string query,
        string? project,
        string? category,
        int clamped,
        bool includeHistory,
        CancellationToken ct)
    {
        if (embeddingProvider is not null && repository.VectorEnabled && !string.IsNullOrWhiteSpace(query))
        {
            return repository.RecallAsync(
                query,
                token => embeddingProvider.EmbedQueryAsync(query, token),
                project,
                category,
                clamped,
                includeHistory,
                ct);
        }

        return repository.RecallAsync(query, queryEmbedding: null, project, category, clamped, includeHistory, ct);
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
        if (cache is null)
        {
            raw = await repository.GetProjectContextAsync(project, clamped, ct);
        }
        else
        {
            var normalizedProject = MemoryRepository.NormalizeProject(project);
            var cacheKey = $"context:{normalizedProject}|{clamped}";
            var cached = await cache.GetOrAddAsync(
                cacheKey,
                token => repository.GetProjectContextAsync(project, clamped, token),
                ct);
            raw = MemoryRepository.RefreshStaleFlags(cached);
        }

        return ApplyContextCharBudget(raw, budget);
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
