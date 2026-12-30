namespace KnowledgeMcp.Memory;

public sealed record MemoryItem(
    string Id,
    string Project,
    string Category,
    string Fact,
    string UpdatedAt,
    string? ExpiresAt = null,
    string? RelatedFiles = null,
    bool? IsStale = null,
    string? ValidTo = null,
    string? SupersededBy = null,
    string? DetailDocId = null,
    int? SlotVersion = null,
    string? SyncScope = null,
    int? ReuseCount = null,
    bool? Pinned = null);

public sealed record RememberResult(
    string Status,
    MemoryItem Memory,
    string? SupersededId = null,
    IReadOnlyList<MemoryItem>? SimilarExisting = null,
    string? Hint = null,
    IReadOnlyList<string>? SimilarIds = null,
    bool? WasSplit = null,
    string? DetailDocId = null);

public sealed record ProjectContextResult(
    string Project,
    IReadOnlyList<MemoryItem> ActiveCheckpoints,
    IReadOnlyList<MemoryItem> GlobalPreferences,
    IReadOnlyList<MemoryItem> ActiveHandoffsAndTodos,
    IReadOnlyList<MemoryItem> ProjectDecisionsAndGotchas);

public sealed record ForgetResult(
    bool Deleted,
    string Id);
