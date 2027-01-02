using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using KnowledgeMcp.Security;
using KnowledgeMcp.Storage;
using Microsoft.Data.Sqlite;

namespace KnowledgeMcp.Memory;

public sealed class MemoryRepository(KnowledgeDb db)
{
    public const int MaxFactLength = 500;
    public const int DefaultTransientTtlDays = 14;
    public const int DefaultCheckpointTtlDays = 7;
    private const double MergeDistanceThreshold = 0.08;
    private const double DefaultConflictDistanceThreshold = 0.22;
    private const double VectorRecallDistanceThreshold = 0.85;

    internal static double ResolveConflictDistanceThreshold()
    {
        var raw = Environment.GetEnvironmentVariable("KNOWLEDGE_MCP_SIMILAR_THRESHOLD");
        if (!string.IsNullOrWhiteSpace(raw)
            && double.TryParse(raw.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var parsed)
            && !double.IsNaN(parsed) && !double.IsInfinity(parsed))
        {
            return Math.Clamp(parsed, 0.05, 0.60);
        }

        return DefaultConflictDistanceThreshold;
    }
    private const double ProjectRecallBoost = 0.002;
    private const double RecencyWeight = 0.003;
    private const double StalePenalty = -0.004;
    private const long PruneThrottleTicks = TimeSpan.TicksPerSecond * 60;
    private const string MemorySelectColumns =
        "m.id, m.project, m.category, m.fact, m.updated_at, m.expires_at, m.related_files, m.valid_to, m.superseded_by";

    private long _lastPruneUtcTicks;

    public static readonly FrozenSet<string> ValidCategories = new[]
    {
        "preference", "decision", "gotcha", "handoff", "todo", "checkpoint"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public bool VectorEnabled => db.VectorEnabled;

    internal long GetMemWriteGenerationFast() => db.GetMemWriteGenerationFast();

    public static (string Summary, string? FullDetailBody, bool WasSplit, string SyncScope) NormalizeAndSplitFact(string fact)
    {
        var hadPrivateTag = !string.IsNullOrEmpty(fact) && fact.Contains("<private", StringComparison.OrdinalIgnoreCase);
        var stripped = ContentSecurityGuard.StripPrivateAndContextTags(fact);
        var normalizedFact = TextFormatting.CollapseWhitespace(stripped);
        if (string.IsNullOrEmpty(normalizedFact))
        {
            throw new ArgumentException("fact must not be empty.", nameof(fact));
        }

        if (ContentSecurityGuard.IsOnlyRedactedPlaceholder(normalizedFact))
        {
            throw new ArgumentException(
                "fact contained only <private> or injected context content; nothing persisted.",
                nameof(fact));
        }

        var threat = ContentSecurityGuard.DetectMemoryThreat(normalizedFact);
        if (threat is not null)
        {
            throw new ArgumentException(
                $"fact rejected by security guard ({threat}). Never store secrets, invisible BiDi characters, or prompt-injection payloads in shared memory.",
                nameof(fact));
        }

        var syncScope = hadPrivateTag ? "local_only" : "shared";
        if (normalizedFact.Length <= MaxFactLength)
        {
            return (normalizedFact, null, false, syncScope);
        }

        // Deterministic zero-LLM split: preserve <=500-char summary + full lossless detail document
        var summary = TextFormatting.NormalizeSummary(normalizedFact, normalizedFact, MaxFactLength);
        return (summary, stripped.Trim(), true, syncScope);
    }

    public static string NormalizeAndValidateFact(string fact)
        => NormalizeAndSplitFact(fact).Summary;

    public static string NormalizeAndValidateCategory(string category)
    {
        if (string.IsNullOrWhiteSpace(category))
        {
            throw new ArgumentException(
                "Category must not be empty. Expected one of: preference, decision, gotcha, handoff, todo, checkpoint.",
                nameof(category));
        }

        var normalized = category.Trim().ToLowerInvariant();
        if (!ValidCategories.Contains(normalized))
        {
            throw new ArgumentException(
                $"Invalid category '{category}'. Expected one of: preference, decision, gotcha, handoff, todo, checkpoint.",
                nameof(category));
        }

        return normalized;
    }

    public static string? NormalizeOptionalCategory(string? category)
        => string.IsNullOrWhiteSpace(category) ? null : NormalizeAndValidateCategory(category);

    public static string? NormalizeSlot(string? slot)
        => string.IsNullOrWhiteSpace(slot) ? null : TextFormatting.Slugify(slot.Trim(), maxLength: 36);

    public static string? NormalizeRelatedFiles(string? relatedFiles)
    {
        if (string.IsNullOrWhiteSpace(relatedFiles))
        {
            return null;
        }

        var parts = relatedFiles
            .Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(10)
            .ToArray();

        return parts.Length == 0 ? null : string.Join(", ", parts);
    }

    public static string NormalizeProject(string? project)
    {
        if (string.IsNullOrWhiteSpace(project))
        {
            return "global";
        }

        var trimmed = project.Trim();
        return string.Equals(trimmed, "global", StringComparison.OrdinalIgnoreCase)
            ? "global"
            : TextFormatting.Slugify(trimmed, maxLength: 48);
    }

    public static (string? StartIso, string? EndIso) NormalizeDateBounds(string? dateStart, string? dateEnd)
    {
        return (
            ParseDateBound(dateStart, isEnd: false, nameof(dateStart)),
            ParseDateBound(dateEnd, isEnd: true, nameof(dateEnd)));
    }

    private static string? ParseDateBound(string? raw, bool isEnd, string paramName)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var trimmed = raw.Trim();
        var isDateOnly = trimmed.Length == 10 && trimmed[4] == '-' && trimmed[7] == '-';
        if (isDateOnly
            && DateOnly.TryParseExact(trimmed, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateOnly))
        {
            var dt = isEnd
                ? new DateTimeOffset(dateOnly.Year, dateOnly.Month, dateOnly.Day, 23, 59, 59, 999, TimeSpan.Zero)
                : new DateTimeOffset(dateOnly.Year, dateOnly.Month, dateOnly.Day, 0, 0, 0, 0, TimeSpan.Zero);
            return KnowledgeRepository.FormatUtc(dt);
        }

        if (!DateTimeOffset.TryParse(
                trimmed,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var parsed))
        {
            throw new ArgumentException(
                $"Invalid ISO date/timestamp '{raw}'. Expected YYYY-MM-DD or ISO-8601 timestamp.",
                paramName);
        }

        var utc = parsed.ToUniversalTime();
        if (isEnd && utc.Millisecond == 0 && !trimmed.Contains('.', StringComparison.Ordinal))
        {
            utc = utc.AddMilliseconds(999);
        }

        return KnowledgeRepository.FormatUtc(utc);
    }

    public async Task<RememberResult> RememberAsync(
        string fact,
        string category,
        string? project = null,
        ReadOnlyMemory<float>? embedding = null,
        string? supersedeId = null,
        int? ttlDays = null,
        DateTimeOffset? nowOverride = null,
        string? slot = null,
        string? relatedFiles = null,
        CancellationToken ct = default,
        bool alreadyValidated = false)
    {
        var (normalizedFact, fullDetailBody, wasSplit, syncScope) = alreadyValidated
            ? (fact, (string?)null, false, "shared")
            : NormalizeAndSplitFact(fact);
        var normalizedCategory = alreadyValidated ? category : NormalizeAndValidateCategory(category);
        var normalizedProject = alreadyValidated ? (project ?? "global") : NormalizeProject(project);
        var normalizedSlot = NormalizeSlot(slot);
        var normalizedFiles = NormalizeRelatedFiles(relatedFiles);
        var now = nowOverride ?? DateTimeOffset.UtcNow;
        var nowStr = KnowledgeRepository.FormatUtc(now);
        var expiresAtStr = ComputeExpiresAt(normalizedCategory, ttlDays, now);
        string? detailDocId = null;

        if (wasSplit && !string.IsNullOrWhiteSpace(fullDetailBody))
        {
            detailDocId = $"note:mem-detail-{UlidGenerator.NewUlid(now).ToLowerInvariant()}";
            var docsRepo = new KnowledgeRepository(db);
            var detailTitle = TextFormatting.NormalizeSummary(normalizedFact, detailDocId, 100);
            var detailBody = $"# {detailTitle}\n\n- Project: `{normalizedProject}`\n- Category: `{normalizedCategory}`\n\n## Full Detail\n\n{fullDetailBody}";
            await docsRepo.UpsertAsync(new KnowledgeDocument(
                Id: detailDocId,
                Kind: "note",
                Title: detailTitle,
                SourceUrl: null,
                PublishedAt: now,
                OneLineSummary: TextFormatting.NormalizeSummary(normalizedFact, detailTitle),
                Tags: $"note,memory-detail,{normalizedProject},{normalizedCategory}",
                BodyMd: detailBody,
                CollectedAt: now), ct);
        }

        await using var connection = db.OpenConnection(loadVec: db.VectorEnabled);
        await using var transaction = connection.BeginTransaction(deferred: false);

        await PruneExpiredCoreAsync(connection, transaction, nowStr, ct);

        var isCheckpoint = string.Equals(normalizedCategory, "checkpoint", StringComparison.Ordinal);
        var plannedNewId = normalizedSlot is not null
            ? $"mem:{normalizedProject}:{normalizedCategory}:{normalizedSlot}"
            : $"mem:{UlidGenerator.NewUlid(now).ToLowerInvariant()}";

        string? actualSupersededId = null;
        if (!string.IsNullOrWhiteSpace(supersedeId))
        {
            var trimmedSupersede = supersedeId.Trim();
            var isSameAsSlot = normalizedSlot is not null
                && string.Equals(trimmedSupersede, plannedNewId, StringComparison.Ordinal);

            if (isSameAsSlot)
            {
                actualSupersededId = await FindRowIdByIdAsync(connection, transaction, trimmedSupersede, ct) is not null
                    ? trimmedSupersede
                    : null;
            }
            else
            {
                var superseded = isCheckpoint
                    ? await DeleteMemoryCoreAsync(connection, transaction, trimmedSupersede, normalizedProject, ct)
                    : await ArchiveMemoryCoreAsync(connection, transaction, trimmedSupersede, nowStr, plannedNewId, renameToId: null, normalizedProject, ct);
                if (superseded)
                {
                    actualSupersededId = trimmedSupersede;
                }
            }
        }

        if (normalizedSlot is not null)
        {
            var slotId = plannedNewId;
            var existingSlotRowId = await FindRowIdByIdAsync(connection, transaction, slotId, ct);
            if (existingSlotRowId is not null)
            {
                if (isCheckpoint)
                {
                    await UpdateMemoryCoreAsync(
                        connection,
                        transaction,
                        existingSlotRowId.Value,
                        slotId,
                        normalizedCategory,
                        normalizedFact,
                        nowStr,
                        expiresAtStr,
                        normalizedFiles,
                        embedding,
                        ct,
                        incrementReuse: false,
                        detailDocId: detailDocId);

                    await transaction.CommitAsync(ct);
                    return new RememberResult(
                        Status: "updated_slot",
                        Memory: new MemoryItem(slotId, normalizedProject, normalizedCategory, normalizedFact, nowStr, expiresAtStr, normalizedFiles, ComputeStaleFlag(normalizedFiles, nowStr), DetailDocId: detailDocId, SyncScope: syncScope),
                        SupersededId: actualSupersededId,
                        Hint: wasSplit ? $"Input exceeded {MaxFactLength} chars and was losslessly split into linked document '{detailDocId}'." : null,
                        WasSplit: wasSplit ? true : null,
                        DetailDocId: detailDocId);
                }

                var archivedSlotId = await BuildUniqueArchiveSlotIdAsync(connection, transaction, slotId, now, ct);
                await ArchiveMemoryCoreAsync(connection, transaction, slotId, nowStr, slotId, renameToId: archivedSlotId, normalizedProject, ct);

                var replacedSlotRowId = await InsertMemoryCoreAsync(
                    connection,
                    transaction,
                    slotId,
                    normalizedProject,
                    normalizedCategory,
                    normalizedFact,
                    nowStr,
                    expiresAtStr,
                    normalizedFiles,
                    ct);

                if (db.VectorEnabled && embedding is { Length: KnowledgeDb.EmbeddingDimensions } replacedSlotVec)
                {
                    await UpsertMemoryVectorCoreAsync(connection, transaction, replacedSlotRowId, replacedSlotVec, ct);
                }

                await transaction.CommitAsync(ct);
                return new RememberResult(
                    Status: "updated_slot",
                    Memory: new MemoryItem(slotId, normalizedProject, normalizedCategory, normalizedFact, nowStr, expiresAtStr, normalizedFiles, ComputeStaleFlag(normalizedFiles, nowStr)),
                    SupersededId: actualSupersededId);
            }

            var insertedSlotRowId = await InsertMemoryCoreAsync(
                connection,
                transaction,
                slotId,
                normalizedProject,
                normalizedCategory,
                normalizedFact,
                nowStr,
                expiresAtStr,
                normalizedFiles,
                ct);

            if (db.VectorEnabled && embedding is { Length: KnowledgeDb.EmbeddingDimensions } slotVec)
            {
                await UpsertMemoryVectorCoreAsync(connection, transaction, insertedSlotRowId, slotVec, ct);
            }

            await transaction.CommitAsync(ct);
            return new RememberResult(
                Status: "created",
                Memory: new MemoryItem(slotId, normalizedProject, normalizedCategory, normalizedFact, nowStr, expiresAtStr, normalizedFiles, ComputeStaleFlag(normalizedFiles, nowStr)),
                SupersededId: actualSupersededId);
        }

        var exactMatch = await FindExactFactAsync(connection, transaction, normalizedProject, normalizedCategory, normalizedFact, ct);
        if (exactMatch is not null)
        {
            var mergedExactFiles = normalizedFiles ?? exactMatch.Value.RelatedFiles;
            await UpdateMemoryCoreAsync(
                connection,
                transaction,
                exactMatch.Value.RowId,
                exactMatch.Value.Id,
                normalizedCategory,
                normalizedFact,
                nowStr,
                expiresAtStr,
                mergedExactFiles,
                embedding,
                ct,
                incrementReuse: true,
                detailDocId: detailDocId);

            if (actualSupersededId is not null && !isCheckpoint)
            {
                await UpdateSupersededByAsync(connection, transaction, actualSupersededId, exactMatch.Value.Id, ct);
            }

            await transaction.CommitAsync(ct);
            return new RememberResult(
                Status: "merged_duplicate",
                Memory: new MemoryItem(exactMatch.Value.Id, normalizedProject, normalizedCategory, normalizedFact, nowStr, expiresAtStr, mergedExactFiles, ComputeStaleFlag(mergedExactFiles, nowStr), DetailDocId: detailDocId, SyncScope: syncScope),
                SupersededId: actualSupersededId,
                WasSplit: wasSplit ? true : null,
                DetailDocId: detailDocId);
        }

        List<MemoryItem>? similarExisting = null;
        if (db.VectorEnabled && embedding is { Length: KnowledgeDb.EmbeddingDimensions } vec)
        {
            var neighbors = await FindVectorNeighborsAsync(connection, transaction, vec, normalizedProject, nowStr, ResolveConflictDistanceThreshold(), limit: 5, ct);
            if (neighbors.Count > 0)
            {
                var closest = neighbors[0];
                if (closest.Distance < MergeDistanceThreshold
                    && string.Equals(closest.Item.Project, normalizedProject, StringComparison.Ordinal)
                    && string.Equals(closest.Item.Category, normalizedCategory, StringComparison.Ordinal))
                {
                    await UpdateMemoryCoreAsync(
                        connection,
                        transaction,
                        closest.RowId,
                        closest.Item.Id,
                        normalizedCategory,
                        normalizedFact,
                        nowStr,
                        expiresAtStr,
                        normalizedFiles ?? closest.Item.RelatedFiles,
                        vec,
                        ct,
                        incrementReuse: true,
                        detailDocId: detailDocId);

                    if (actualSupersededId is not null && !isCheckpoint)
                    {
                        await UpdateSupersededByAsync(connection, transaction, actualSupersededId, closest.Item.Id, ct);
                    }

                    await transaction.CommitAsync(ct);
                    var mergedFiles = normalizedFiles ?? closest.Item.RelatedFiles;
                    return new RememberResult(
                        Status: "merged_duplicate",
                        Memory: new MemoryItem(closest.Item.Id, normalizedProject, normalizedCategory, normalizedFact, nowStr, expiresAtStr, mergedFiles, ComputeStaleFlag(mergedFiles, nowStr), DetailDocId: detailDocId, SyncScope: syncScope),
                        SupersededId: actualSupersededId,
                        WasSplit: wasSplit ? true : null,
                        DetailDocId: detailDocId);
                }

                similarExisting = [.. neighbors.Select(static n => n.Item)];
            }
        }

        var newId = plannedNewId;
        var insertedRowId = await InsertMemoryCoreAsync(
            connection,
            transaction,
            newId,
            normalizedProject,
            normalizedCategory,
            normalizedFact,
            nowStr,
            expiresAtStr,
            normalizedFiles,
            ct,
            syncScope: syncScope,
            detailDocId: detailDocId);

        if (db.VectorEnabled && embedding is { Length: KnowledgeDb.EmbeddingDimensions } insertVec)
        {
            await UpsertMemoryVectorCoreAsync(connection, transaction, insertedRowId, insertVec, ct);
        }

        await transaction.CommitAsync(ct);

        var splitHint = wasSplit ? $"Input exceeded {MaxFactLength} chars and was losslessly split into linked document '{detailDocId}'." : null;
        var similarHint = similarExisting is { Count: > 0 }
            ? "Similar memory already exists. If the policy/state changed, replace it via supersede_id or remove the outdated entry via forget."
            : null;
        var hint = splitHint is not null && similarHint is not null
            ? $"{splitHint} {similarHint}"
            : splitHint ?? similarHint;
        var similarIds = similarExisting is { Count: > 0 }
            ? similarExisting.Select(static x => x.Id).ToArray()
            : null;

        return new RememberResult(
            Status: "created",
            Memory: new MemoryItem(newId, normalizedProject, normalizedCategory, normalizedFact, nowStr, expiresAtStr, normalizedFiles, ComputeStaleFlag(normalizedFiles, nowStr), DetailDocId: detailDocId, SyncScope: syncScope),
            SupersededId: actualSupersededId,
            SimilarExisting: similarExisting,
            Hint: hint,
            SimilarIds: similarIds,
            WasSplit: wasSplit ? true : null,
            DetailDocId: detailDocId);
    }

    /// <summary>
    /// Point-in-time ("as-of") bitemporal query: returns memories valid at the given ISO-8601 timestamp
    /// based on valid_from / valid_to / deleted_at.
    /// </summary>
    public async Task<IReadOnlyList<MemoryItem>> RecallAsOfAsync(
        string asOfTimestamp,
        string? query = null,
        string? project = null,
        string? category = null,
        int limit = 5,
        CancellationToken ct = default)
    {
        if (!DateTimeOffset.TryParse(asOfTimestamp, out var parsedAsOf))
        {
            throw new ArgumentException($"Invalid as_of timestamp: '{asOfTimestamp}'. Expected ISO-8601 format.", nameof(asOfTimestamp));
        }

        var asOfIso = KnowledgeRepository.FormatUtc(parsedAsOf.ToUniversalTime());
        var clamped = Math.Clamp(limit, 1, 20);
        var normalizedProject = string.IsNullOrWhiteSpace(project) || project == "*" ? null : NormalizeProject(project);
        var normalizedCategory = string.IsNullOrWhiteSpace(category) ? null : NormalizeAndValidateCategory(category);
        var normalizedQuery = string.IsNullOrWhiteSpace(query) ? null : query.Trim();

        await using var conn = db.OpenConnection(loadVec: false);
        await using var cmd = conn.CreateCommand();
        var sql = $"""
            SELECT {MemorySelectColumns}
            FROM agent_memories m
            WHERE COALESCE(m.valid_from, m.created_at) <= $asOf
              AND (m.valid_to IS NULL OR m.valid_to = '{KnowledgeDb.MaxValidityTs}' OR m.valid_to > $asOf)
              AND (m.deleted_at IS NULL OR m.deleted_at > $asOf)
            """;

        cmd.Parameters.AddWithValue("$asOf", asOfIso);

        if (normalizedProject is not null)
        {
            sql += " AND (m.project = $project OR m.project = 'global')";
            cmd.Parameters.AddWithValue("$project", normalizedProject);
        }

        if (normalizedCategory is not null)
        {
            sql += " AND m.category = $category";
            cmd.Parameters.AddWithValue("$category", normalizedCategory);
        }

        if (normalizedQuery is not null)
        {
            sql += " AND m.fact LIKE $q";
            cmd.Parameters.AddWithValue("$q", $"%{normalizedQuery}%");
        }

        sql += " ORDER BY m.updated_at DESC LIMIT $limit;";
        cmd.Parameters.AddWithValue("$limit", clamped);
        cmd.CommandText = sql;

        var results = new List<MemoryItem>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            results.Add(new MemoryItem(
                Id: reader.GetString(0),
                Project: reader.GetString(1),
                Category: reader.GetString(2),
                Fact: reader.GetString(3),
                UpdatedAt: reader.GetString(4),
                ExpiresAt: reader.IsDBNull(5) ? null : reader.GetString(5),
                RelatedFiles: reader.IsDBNull(6) ? null : reader.GetString(6),
                ValidTo: reader.IsDBNull(7) ? null : reader.GetString(7),
                SupersededBy: reader.IsDBNull(8) ? null : reader.GetString(8)));
        }

        return results;
    }

    public Task<IReadOnlyList<MemoryItem>> RecallAsync(
        string query,
        ReadOnlyMemory<float>? queryEmbedding,
        string? project = null,
        string? category = null,
        int limit = 5,
        bool includeHistory = false,
        string? file = null,
        string? dateStart = null,
        string? dateEnd = null,
        CancellationToken ct = default)
    {
        Func<CancellationToken, Task<float[]>>? embedFn = queryEmbedding is { Length: KnowledgeDb.EmbeddingDimensions } vec
            ? _ => Task.FromResult(vec.ToArray())
            : null;
        return RecallAsync(query, embedFn, project, category, limit, includeHistory, file, dateStart, dateEnd, ct);
    }

    public async Task<IReadOnlyList<MemoryItem>> RecallAsync(
        string query,
        Func<CancellationToken, Task<float[]>>? embedQueryAsync,
        string? project = null,
        string? category = null,
        int limit = 5,
        bool includeHistory = false,
        string? file = null,
        string? dateStart = null,
        string? dateEnd = null,
        CancellationToken ct = default)
    {
        var validatedCategory = NormalizeOptionalCategory(category);
        limit = Math.Clamp(limit, 1, 10);
        var normalizedFile = NormalizeFileFilter(file);
        var (normStart, normEnd) = NormalizeDateBounds(dateStart, dateEnd);

        var scopeProject = ResolveRecallProjectFilter(project);
        var now = DateTimeOffset.UtcNow;
        var nowStr = KnowledgeRepository.FormatUtc(now);

        await PruneExpiredThrottledAsync(nowStr, ct);

        if (string.IsNullOrWhiteSpace(query))
        {
            if (scopeProject is null && validatedCategory is null && normalizedFile is null && normStart is null && normEnd is null)
            {
                return [];
            }

            return await QueryFilteredMemoriesAsync(scopeProject, validatedCategory, normalizedFile, normStart, normEnd, nowStr, limit, includeHistory, ct);
        }

        var candidateCount = Math.Max(limit * 3, 20);
        var lexicalTask = SearchMemoriesLexicalAsync(query, scopeProject, validatedCategory, normalizedFile, normStart, normEnd, nowStr, candidateCount, includeHistory, ct);
        var preloadTask = db.VectorEnabled && embedQueryAsync is not null
            ? db.VectorIndex.EnsureMemoriesLoadedAsync(ct)
            : Task.CompletedTask;
        var embedTask = db.VectorEnabled && embedQueryAsync is not null
            ? embedQueryAsync(ct)
            : null;

        if (embedTask is null)
        {
            var lexicalOnly = await lexicalTask;
            return lexicalOnly.Count <= limit ? lexicalOnly : [.. lexicalOnly.Take(limit)];
        }

        var queryVec = await embedTask;
        await preloadTask;
        var vectorTask = queryVec is { Length: KnowledgeDb.EmbeddingDimensions }
            ? SearchMemoriesVectorAsync(queryVec, scopeProject, validatedCategory, normalizedFile, normStart, normEnd, nowStr, candidateCount, ct)
            : null;

        var lexical = await lexicalTask;
        if (vectorTask is null)
        {
            return lexical.Count <= limit ? lexical : [.. lexical.Take(limit)];
        }

        var semantic = await vectorTask;
        if (semantic.Count == 0)
        {
            return lexical.Count <= limit ? lexical : [.. lexical.Take(limit)];
        }

        return FuseRecallResults(lexical, semantic, scopeProject, limit, now);
    }

    public async Task<IReadOnlyList<MemoryItem>> RecallMultiQueryAsync(
        IReadOnlyList<string> queries,
        Func<string, CancellationToken, Task<float[]>>? embedQueryAsync,
        string? project = null,
        string? category = null,
        int limit = 5,
        bool includeHistory = false,
        string? file = null,
        string? dateStart = null,
        string? dateEnd = null,
        CancellationToken ct = default)
    {
        limit = Math.Clamp(limit, 1, 10);
        var cleaned = new List<string>(Math.Min(5, queries.Count));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < queries.Count && cleaned.Count < 5; i++)
        {
            var q = TextFormatting.CollapseWhitespace(queries[i]);
            if (!string.IsNullOrEmpty(q) && seen.Add(q))
            {
                cleaned.Add(q);
            }
        }

        if (cleaned.Count == 0)
        {
            return await RecallAsync(string.Empty, queryEmbedding: null, project, category, limit, includeHistory, file, dateStart, dateEnd, ct);
        }

        if (cleaned.Count == 1)
        {
            return embedQueryAsync is not null && db.VectorEnabled
                ? await RecallAsync(cleaned[0], token => embedQueryAsync(cleaned[0], token), project, category, limit, includeHistory, file, dateStart, dateEnd, ct)
                : await RecallAsync(cleaned[0], queryEmbedding: null, project, category, limit, includeHistory, file, dateStart, dateEnd, ct);
        }

        if (embedQueryAsync is not null && db.VectorEnabled)
        {
            await db.VectorIndex.EnsureMemoriesLoadedAsync(ct);
        }

        var perQueryLimit = Math.Min(10, Math.Max(limit, 6));
        var tasks = new Task<IReadOnlyList<MemoryItem>>[cleaned.Count];
        for (var i = 0; i < cleaned.Count; i++)
        {
            var q = cleaned[i];
            tasks[i] = embedQueryAsync is not null && db.VectorEnabled
                ? RecallAsync(q, token => embedQueryAsync(q, token), project, category, perQueryLimit, includeHistory, file, dateStart, dateEnd, ct)
                : RecallAsync(q, queryEmbedding: null, project, category, perQueryLimit, includeHistory, file, dateStart, dateEnd, ct);
        }

        var rankedLists = await Task.WhenAll(tasks);
        return RankFusion.FuseMany(
            rankedLists,
            static x => x.Id,
            static x => x.UpdatedAt,
            limit);
    }

    public async Task<IReadOnlyList<MemoryItem>> RecallTimelineAsync(
        string aroundId,
        string? project = null,
        string? category = null,
        int limit = 5,
        bool includeHistory = false,
        string? file = null,
        string? dateStart = null,
        string? dateEnd = null,
        CancellationToken ct = default)
    {
        var validatedCategory = NormalizeOptionalCategory(category);
        limit = Math.Clamp(limit, 1, 10);
        if (string.IsNullOrWhiteSpace(aroundId))
        {
            return [];
        }

        var normalizedFile = NormalizeFileFilter(file);
        var (normStart, normEnd) = NormalizeDateBounds(dateStart, dateEnd);
        var explicitScopeProject = ResolveRecallProjectFilter(project);
        var trimmedId = aroundId.Trim();
        var nowStr = KnowledgeRepository.FormatUtc(DateTimeOffset.UtcNow);
        await PruneExpiredThrottledAsync(nowStr, ct);

        await using var connection = db.OpenConnection(loadVec: false);

        long anchorRid;
        string anchorProject;
        string anchorUpdatedAt;
        MemoryItem anchorItem;

        await using (var anchorCmd = connection.CreateCommand())
        {
            var anchorSql = new StringBuilder($"""
                SELECT m.rid, {MemorySelectColumns}
                FROM agent_memories m
                WHERE m.id = $id
                  AND (m.expires_at IS NULL OR m.expires_at > $now)
                """);
            if (!includeHistory)
            {
                anchorSql.Append("\n  AND m.valid_to IS NULL");
            }

            if (explicitScopeProject is "global")
            {
                anchorSql.Append("\n  AND m.project = 'global'");
            }
            else if (!string.IsNullOrWhiteSpace(explicitScopeProject))
            {
                anchorSql.Append("\n  AND m.project IN ($project, 'global')");
                anchorCmd.Parameters.AddWithValue("$project", explicitScopeProject);
            }

            anchorSql.Append("\nLIMIT 1;");
            anchorCmd.CommandText = anchorSql.ToString();
            anchorCmd.Parameters.AddWithValue("$id", trimmedId);
            anchorCmd.Parameters.AddWithValue("$now", nowStr);

            await using var reader = await anchorCmd.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct))
            {
                return [];
            }

            anchorRid = reader.GetInt64(0);
            var id = reader.GetString(1);
            anchorProject = reader.GetString(2);
            var rawFact = reader.GetString(4);
            anchorUpdatedAt = reader.GetString(5);
            var expiresAt = reader.IsDBNull(6) ? null : reader.GetString(6);
            var relatedFiles = reader.FieldCount > 7 && !reader.IsDBNull(7) ? reader.GetString(7) : null;
            var validTo = reader.FieldCount > 8 && !reader.IsDBNull(8) ? reader.GetString(8) : null;
            var supersededBy = reader.FieldCount > 9 && !reader.IsDBNull(9) ? reader.GetString(9) : null;

            anchorItem = new MemoryItem(
                Id: id,
                Project: anchorProject,
                Category: reader.GetString(3),
                Fact: ContentSecurityGuard.SanitizeMemoryFactForRead(id, rawFact),
                UpdatedAt: anchorUpdatedAt,
                ExpiresAt: expiresAt,
                RelatedFiles: relatedFiles,
                IsStale: ComputeStaleFlag(relatedFiles, anchorUpdatedAt),
                ValidTo: validTo,
                SupersededBy: supersededBy);
        }

        if (limit == 1)
        {
            return [anchorItem];
        }

        var scopeProject = explicitScopeProject ?? anchorProject;
        var beforeCount = (limit - 1) / 2;
        var afterCount = limit - 1 - beforeCount;

        IReadOnlyList<MemoryItem> beforeItems = beforeCount > 0
            ? await QueryTimelineNeighborsAsync(
                connection,
                isBefore: true,
                scopeProject: scopeProject,
                category: validatedCategory,
                file: normalizedFile,
                dateStart: normStart,
                dateEnd: normEnd,
                anchorUpdatedAt: anchorUpdatedAt,
                anchorRid: anchorRid,
                nowStr: nowStr,
                includeHistory: includeHistory,
                limit: beforeCount,
                ct: ct)
            : [];

        IReadOnlyList<MemoryItem> afterItems = afterCount > 0
            ? await QueryTimelineNeighborsAsync(
                connection,
                isBefore: false,
                scopeProject: scopeProject,
                category: validatedCategory,
                file: normalizedFile,
                dateStart: normStart,
                dateEnd: normEnd,
                anchorUpdatedAt: anchorUpdatedAt,
                anchorRid: anchorRid,
                nowStr: nowStr,
                includeHistory: includeHistory,
                limit: afterCount,
                ct: ct)
            : [];

        var timeline = new List<MemoryItem>(beforeItems.Count + 1 + afterItems.Count);
        for (var i = beforeItems.Count - 1; i >= 0; i--)
        {
            timeline.Add(beforeItems[i]);
        }

        timeline.Add(anchorItem);
        timeline.AddRange(afterItems);
        return timeline;
    }

    private static async Task<IReadOnlyList<MemoryItem>> QueryTimelineNeighborsAsync(
        SqliteConnection connection,
        bool isBefore,
        string scopeProject,
        string? category,
        string? file,
        string? dateStart,
        string? dateEnd,
        string anchorUpdatedAt,
        long anchorRid,
        string nowStr,
        bool includeHistory,
        int limit,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        var cmpOp = isBefore ? "<" : ">";
        var orderDir = isBefore ? "DESC" : "ASC";

        var sql = new StringBuilder($"""
            SELECT {MemorySelectColumns}
            FROM agent_memories m
            WHERE (m.expires_at IS NULL OR m.expires_at > $now)
              AND (m.updated_at {cmpOp} $anchorAt OR (m.updated_at = $anchorAt AND m.rid {cmpOp} $anchorRid))
            """);

        if (!includeHistory)
        {
            sql.Append("\n  AND m.valid_to IS NULL");
        }

        AppendScopeAndCategoryFilters(sql, cmd, scopeProject, category);
        AppendFileAndDateFilters(sql, cmd, file, dateStart, dateEnd);

        sql.Append($"\nORDER BY m.updated_at {orderDir}, m.rid {orderDir}\nLIMIT $limit;");
        cmd.CommandText = sql.ToString();
        cmd.Parameters.AddWithValue("$now", nowStr);
        cmd.Parameters.AddWithValue("$anchorAt", anchorUpdatedAt);
        cmd.Parameters.Add("$anchorRid", SqliteType.Integer).Value = anchorRid;
        cmd.Parameters.Add("$limit", SqliteType.Integer).Value = limit;

        return await ReadMemoryItemsAsync(cmd, ct);
    }

    internal static double ComputeRecencyBoost(string category, string updatedAtIso, DateTimeOffset now)
    {
        var tauDays = category.ToLowerInvariant() switch
        {
            "handoff" or "todo" or "checkpoint" => 7.0,
            "gotcha" => 90.0,
            "decision" => 180.0,
            "preference" => 0.0,
            _ => 90.0
        };

        if (tauDays <= 0.0)
        {
            return RecencyWeight;
        }

        if (!DateTimeOffset.TryParse(
                updatedAtIso,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var updatedAt))
        {
            return 0.0;
        }

        var ageDays = Math.Max(0.0, (now - updatedAt).TotalDays);
        return RecencyWeight * Math.Exp(-ageDays / tauDays);
    }

    private static IReadOnlyList<MemoryItem> FuseRecallResults(
        IReadOnlyList<MemoryItem> lexical,
        IReadOnlyList<MemoryItem> semantic,
        string? scopeProject,
        int limit,
        DateTimeOffset now)
    {
        var applyProjectBoost = scopeProject is not null and not "global";

        return RankFusion.Fuse(
            lexical,
            semantic,
            static x => x.Id,
            static x => x.UpdatedAt,
            limit,
            item =>
            {
                var extra = ComputeRecencyBoost(item.Category, item.UpdatedAt, now);
                if (applyProjectBoost && string.Equals(item.Project, scopeProject, StringComparison.Ordinal))
                {
                    extra += ProjectRecallBoost;
                }

                if (item.IsStale == true)
                {
                    extra += StalePenalty;
                }

                return extra;
            });
    }

    public async Task<ProjectContextResult> GetProjectContextAsync(
        string project,
        int limitPerSection = 5,
        CancellationToken ct = default)
    {
        var normalizedProject = NormalizeProject(project);
        var limit = Math.Clamp(limitPerSection, 1, 10);
        var nowStr = KnowledgeRepository.FormatUtc(DateTimeOffset.UtcNow);

        await PruneExpiredThrottledAsync(nowStr, ct);

        await using var connection = db.OpenConnection(loadVec: false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT 0 AS sec, id, project, category, fact, updated_at, expires_at, related_files, valid_to, superseded_by
            FROM (
                SELECT {MemorySelectColumns}
                FROM agent_memories m
                WHERE m.project = $project AND m.category = 'checkpoint'
                  AND m.valid_to IS NULL AND (m.expires_at IS NULL OR m.expires_at > $now)
                ORDER BY m.updated_at DESC
                LIMIT $limit
            )
            UNION ALL
            SELECT 1 AS sec, id, project, category, fact, updated_at, expires_at, related_files, valid_to, superseded_by
            FROM (
                SELECT {MemorySelectColumns}
                FROM agent_memories m
                WHERE m.project = 'global' AND m.category = 'preference'
                  AND m.valid_to IS NULL AND (m.expires_at IS NULL OR m.expires_at > $now)
                ORDER BY m.updated_at DESC
                LIMIT $limit
            )
            UNION ALL
            SELECT 2 AS sec, id, project, category, fact, updated_at, expires_at, related_files, valid_to, superseded_by
            FROM (
                SELECT {MemorySelectColumns}
                FROM agent_memories m
                WHERE m.project = $project AND m.category IN ('handoff', 'todo')
                  AND m.valid_to IS NULL AND (m.expires_at IS NULL OR m.expires_at > $now)
                ORDER BY m.updated_at DESC
                LIMIT $limit
            )
            UNION ALL
            SELECT 3 AS sec, id, project, category, fact, updated_at, expires_at, related_files, valid_to, superseded_by
            FROM (
                SELECT {MemorySelectColumns}
                FROM agent_memories m
                WHERE m.project = $project
                  AND m.category IN ('decision', 'gotcha', 'preference')
                  AND NOT (m.project = 'global' AND m.category = 'preference')
                  AND m.valid_to IS NULL AND (m.expires_at IS NULL OR m.expires_at > $now)
                ORDER BY m.updated_at DESC
                LIMIT $limit
            );
            """;
        cmd.Parameters.AddWithValue("$project", normalizedProject);
        cmd.Parameters.AddWithValue("$now", nowStr);
        cmd.Parameters.Add("$limit", SqliteType.Integer).Value = limit;

        var checkpoints = new List<MemoryItem>(limit);
        var globalPrefs = new List<MemoryItem>(limit);
        var handoffs = new List<MemoryItem>(limit);
        var decisions = new List<MemoryItem>(limit);

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var sec = reader.GetInt32(0);
            var id = reader.GetString(1);
            var rawFact = reader.GetString(4);
            var updatedAt = reader.GetString(5);
            var relatedFiles = reader.IsDBNull(7) ? null : reader.GetString(7);
            var item = new MemoryItem(
                Id: id,
                Project: reader.GetString(2),
                Category: reader.GetString(3),
                Fact: ContentSecurityGuard.SanitizeMemoryFactForRead(id, rawFact),
                UpdatedAt: updatedAt,
                ExpiresAt: reader.IsDBNull(6) ? null : reader.GetString(6),
                RelatedFiles: relatedFiles,
                IsStale: ComputeStaleFlag(relatedFiles, updatedAt),
                ValidTo: reader.IsDBNull(8) ? null : reader.GetString(8),
                SupersededBy: reader.IsDBNull(9) ? null : reader.GetString(9));

            switch (sec)
            {
                case 0:
                    checkpoints.Add(item);
                    break;
                case 1:
                    globalPrefs.Add(item);
                    break;
                case 2:
                    handoffs.Add(item);
                    break;
                default:
                    decisions.Add(item);
                    break;
            }
        }

        return new ProjectContextResult(normalizedProject, checkpoints, globalPrefs, handoffs, decisions);
    }

    public async Task<IReadOnlyList<MemoryItem>> GetAllActiveMemoriesAsync(CancellationToken ct = default)
    {
        var nowStr = KnowledgeRepository.FormatUtc(DateTimeOffset.UtcNow);
        await PruneExpiredThrottledAsync(nowStr, ct);

        await using var connection = db.OpenConnection(loadVec: false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = $"""
            SELECT {MemorySelectColumns}
            FROM agent_memories m
            WHERE m.valid_to IS NULL
              AND (m.expires_at IS NULL OR m.expires_at > $now)
            ORDER BY m.project ASC, m.category ASC, m.updated_at DESC;
            """;
        cmd.Parameters.AddWithValue("$now", nowStr);
        return await ReadMemoryItemsAsync(cmd, ct);
    }

    public async Task<ForgetResult> ForgetAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return new ForgetResult(Deleted: false, Id: id?.Trim() ?? string.Empty);
        }

        var trimmed = id.Trim();
        await using var connection = db.OpenConnection(loadVec: db.VectorEnabled);
        await using var transaction = connection.BeginTransaction(deferred: false);

        var deleted = await DeleteMemoryCoreAsync(connection, transaction, trimmed, projectScope: null, ct);
        await transaction.CommitAsync(ct);

        return new ForgetResult(deleted, trimmed);
    }

    public async Task<IReadOnlyList<MemoryItem>> GetMemoriesForEmbeddingAsync(
        bool onlyMissing,
        CancellationToken ct = default)
    {
        var nowStr = KnowledgeRepository.FormatUtc(DateTimeOffset.UtcNow);
        await PruneExpiredThrottledAsync(nowStr, ct);

        var needsVec = onlyMissing && db.VectorEnabled;
        await using var connection = db.OpenConnection(loadVec: needsVec);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = needsVec
            ? $"""
              SELECT {MemorySelectColumns}
              FROM agent_memories m
              LEFT JOIN agent_memories_vec v ON v.mem_rowid = m.rowid
              WHERE v.mem_rowid IS NULL
                AND m.valid_to IS NULL
                AND (m.expires_at IS NULL OR m.expires_at > $now)
              ORDER BY m.updated_at DESC;
              """
            : $"""
              SELECT {MemorySelectColumns}
              FROM agent_memories m
              WHERE m.valid_to IS NULL
                AND (m.expires_at IS NULL OR m.expires_at > $now)
              ORDER BY m.updated_at DESC;
              """;
        cmd.Parameters.AddWithValue("$now", nowStr);

        return await ReadMemoryItemsAsync(cmd, ct);
    }

    public async Task<int> UpsertMemoryVectorBatchAsync(
        IEnumerable<(string MemoryId, ReadOnlyMemory<float> Embedding)> items,
        CancellationToken ct = default)
    {
        if (!db.VectorEnabled)
        {
            return 0;
        }

        await using var connection = db.OpenConnection(loadVec: true);
        await using var transaction = connection.BeginTransaction(deferred: false);

        await using var lookupCmd = connection.CreateCommand();
        lookupCmd.Transaction = transaction;
        lookupCmd.CommandText = "SELECT rowid FROM agent_memories WHERE id = $id LIMIT 1;";
        var pId = lookupCmd.Parameters.Add("$id", SqliteType.Text);

        await using var delCmd = connection.CreateCommand();
        delCmd.Transaction = transaction;
        delCmd.CommandText = "DELETE FROM agent_memories_vec WHERE mem_rowid = $rowid;";
        var pDelRowId = delCmd.Parameters.Add("$rowid", SqliteType.Integer);

        await using var insCmd = connection.CreateCommand();
        insCmd.Transaction = transaction;
        insCmd.CommandText = "INSERT INTO agent_memories_vec(mem_rowid, embedding) VALUES ($rowid, $vec);";
        var pInsRowId = insCmd.Parameters.Add("$rowid", SqliteType.Integer);
        var pInsVec = insCmd.Parameters.Add("$vec", SqliteType.Blob);

        var blob = new byte[KnowledgeDb.EmbeddingDimensions * sizeof(float)];
        var count = 0;
        foreach (var (memoryId, embedding) in items)
        {
            if (embedding.Length != KnowledgeDb.EmbeddingDimensions)
            {
                throw new ArgumentException(
                    $"Expected embedding length {KnowledgeDb.EmbeddingDimensions}, got {embedding.Length}.",
                    nameof(items));
            }

            pId.Value = memoryId;
            var scalar = await lookupCmd.ExecuteScalarAsync(ct);
            if (scalar is null or DBNull)
            {
                continue;
            }

            var rowId = Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
            MemoryMarshal.AsBytes(embedding.Span).CopyTo(blob);

            pDelRowId.Value = rowId;
            await delCmd.ExecuteNonQueryAsync(ct);

            pInsRowId.Value = rowId;
            pInsVec.Value = blob;
            await insCmd.ExecuteNonQueryAsync(ct);
            count++;
        }

        if (count > 0)
        {
            await KnowledgeDb.IncrementWriteGenerationAsync(connection, transaction, ct, bumpDocs: false, bumpMemories: true);
        }

        await transaction.CommitAsync(ct);
        return count;
    }

    public async Task<int> MemoryCountAsync(CancellationToken ct = default)
    {
        await using var connection = db.OpenConnection(loadVec: false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM agent_memories WHERE valid_to IS NULL;";
        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    public async Task<int> MemoryVectorCountAsync(CancellationToken ct = default)
    {
        if (!db.VectorEnabled)
        {
            return 0;
        }

        await using var connection = db.OpenConnection(loadVec: true);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM agent_memories_vec;";
        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    private async Task PruneExpiredThrottledAsync(string nowStr, CancellationToken ct)
    {
        var nowTicks = DateTime.UtcNow.Ticks;
        var prevTicks = Volatile.Read(ref _lastPruneUtcTicks);
        if (nowTicks - prevTicks < PruneThrottleTicks)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _lastPruneUtcTicks, nowTicks, prevTicks) != prevTicks)
        {
            return;
        }

        await PruneExpiredAsync(nowStr, ct);
    }

    private async Task PruneExpiredAsync(string nowStr, CancellationToken ct)
    {
        // Fast non-transactional check using idx_agent_memories_expires before opening a write tx or loading vec0.
        await using (var checkConn = db.OpenConnection(loadVec: false))
        await using (var checkCmd = checkConn.CreateCommand())
        {
            checkCmd.CommandText = "SELECT 1 FROM agent_memories WHERE expires_at IS NOT NULL AND expires_at <= $now AND deleted_at IS NULL LIMIT 1;";
            checkCmd.Parameters.AddWithValue("$now", nowStr);
            if (await checkCmd.ExecuteScalarAsync(ct) is null)
            {
                return;
            }
        }

        await using var connection = db.OpenConnection(loadVec: db.VectorEnabled);
        await using var transaction = connection.BeginTransaction(deferred: false);
        await PruneExpiredCoreAsync(connection, transaction, nowStr, ct);
        await transaction.CommitAsync(ct);
    }

    private async Task PruneExpiredCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string nowStr,
        CancellationToken ct)
    {
        await using (var existsCmd = connection.CreateCommand())
        {
            existsCmd.Transaction = transaction;
            existsCmd.CommandText = "SELECT 1 FROM agent_memories WHERE expires_at IS NOT NULL AND expires_at <= $now AND deleted_at IS NULL LIMIT 1;";
            existsCmd.Parameters.AddWithValue("$now", nowStr);
            if (await existsCmd.ExecuteScalarAsync(ct) is null)
            {
                return;
            }
        }

        if (db.VectorEnabled)
        {
            await using var delVec = connection.CreateCommand();
            delVec.Transaction = transaction;
            delVec.CommandText = """
                DELETE FROM agent_memories_vec
                WHERE mem_rowid IN (
                    SELECT rowid FROM agent_memories
                    WHERE expires_at IS NOT NULL AND expires_at <= $now AND deleted_at IS NULL
                );
                """;
            delVec.Parameters.AddWithValue("$now", nowStr);
            await delVec.ExecuteNonQueryAsync(ct);
        }

        // v2.9.1: Soft-tombstone expired memories instead of hard-deleting so Op-Log sync propagates expiry tombstones across devices.
        await using var delMem = connection.CreateCommand();
        delMem.Transaction = transaction;
        delMem.CommandText = """
            UPDATE agent_memories
            SET deleted_at = $now,
                valid_to = $now,
                superseded_by = COALESCE(superseded_by, 'expired:ttl'),
                updated_at = $now,
                slot_version = slot_version + 1,
                hlc = $hlc
            WHERE expires_at IS NOT NULL AND expires_at <= $now AND deleted_at IS NULL;
            """;
        delMem.Parameters.AddWithValue("$now", nowStr);
        delMem.Parameters.AddWithValue("$hlc", db.Clock.Next().Format());
        await delMem.ExecuteNonQueryAsync(ct);
    }

    private async Task<bool> DeleteMemoryCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        string? projectScope,
        CancellationToken ct)
    {
        var projFilter = string.IsNullOrWhiteSpace(projectScope) ? string.Empty : " AND project = $project";
        if (db.VectorEnabled)
        {
            await using var delVec = connection.CreateCommand();
            delVec.Transaction = transaction;
            delVec.CommandText = $"""
                DELETE FROM agent_memories_vec
                WHERE mem_rowid IN (SELECT rowid FROM agent_memories WHERE id = $id{projFilter});
                """;
            delVec.Parameters.AddWithValue("$id", id);
            if (!string.IsNullOrWhiteSpace(projectScope))
            {
                delVec.Parameters.AddWithValue("$project", projectScope);
            }

            await delVec.ExecuteNonQueryAsync(ct);
        }

        await using var delMem = connection.CreateCommand();
        delMem.Transaction = transaction;
        delMem.CommandText = $"DELETE FROM agent_memories WHERE id = $id{projFilter};";
        delMem.Parameters.AddWithValue("$id", id);
        if (!string.IsNullOrWhiteSpace(projectScope))
        {
            delMem.Parameters.AddWithValue("$project", projectScope);
        }

        return await delMem.ExecuteNonQueryAsync(ct) > 0;
    }

    private async Task<bool> ArchiveMemoryCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        string validTo,
        string supersededBy,
        string? renameToId,
        string? projectScope,
        CancellationToken ct)
    {
        var projFilter = string.IsNullOrWhiteSpace(projectScope) ? string.Empty : " AND project = $project";
        if (db.VectorEnabled)
        {
            await using var delVec = connection.CreateCommand();
            delVec.Transaction = transaction;
            delVec.CommandText = $"""
                DELETE FROM agent_memories_vec
                WHERE mem_rowid IN (SELECT rowid FROM agent_memories WHERE id = $id AND valid_to IS NULL{projFilter});
                """;
            delVec.Parameters.AddWithValue("$id", id);
            if (!string.IsNullOrWhiteSpace(projectScope))
            {
                delVec.Parameters.AddWithValue("$project", projectScope);
            }

            await delVec.ExecuteNonQueryAsync(ct);
        }

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = renameToId is not null
            ? $"""
              UPDATE agent_memories
              SET id = $newId,
                  valid_to = $validTo,
                  superseded_by = $supersededBy
              WHERE id = $id AND valid_to IS NULL{projFilter};
              """
            : $"""
              UPDATE agent_memories
              SET valid_to = $validTo,
                  superseded_by = $supersededBy
              WHERE id = $id AND valid_to IS NULL{projFilter};
              """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$validTo", validTo);
        cmd.Parameters.AddWithValue("$supersededBy", supersededBy);
        if (!string.IsNullOrWhiteSpace(projectScope))
        {
            cmd.Parameters.AddWithValue("$project", projectScope);
        }

        if (renameToId is not null)
        {
            cmd.Parameters.AddWithValue("$newId", renameToId);
        }

        return await cmd.ExecuteNonQueryAsync(ct) > 0;
    }

    private static async Task UpdateSupersededByAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string archivedId,
        string finalTargetId,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "UPDATE agent_memories SET superseded_by = $target WHERE id = $id AND valid_to IS NOT NULL;";
        cmd.Parameters.AddWithValue("$target", finalTargetId);
        cmd.Parameters.AddWithValue("$id", archivedId);
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<string> BuildUniqueArchiveSlotIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string slotId,
        DateTimeOffset now,
        CancellationToken ct)
    {
        var baseArchiveId = $"{slotId}@{now.UtcDateTime:yyyyMMddHHmmssfff}";
        var candidate = baseArchiveId;
        var suffix = 2;

        while (true)
        {
            await using var check = connection.CreateCommand();
            check.Transaction = transaction;
            check.CommandText = "SELECT 1 FROM agent_memories WHERE id = $id LIMIT 1;";
            check.Parameters.AddWithValue("$id", candidate);
            if (await check.ExecuteScalarAsync(ct) is null)
            {
                return candidate;
            }

            candidate = $"{baseArchiveId}-{suffix++}";
        }
    }

    private static async Task<long?> FindRowIdByIdAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT rowid FROM agent_memories WHERE id = $id AND valid_to IS NULL LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", id);

        var scalar = await cmd.ExecuteScalarAsync(ct);
        return scalar is null or DBNull ? null : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
    }

    private static async Task<(long RowId, string Id, string? RelatedFiles)?> FindExactFactAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string project,
        string category,
        string fact,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT rowid, id, related_files
            FROM agent_memories
            WHERE project = $project
              AND category = $category
              AND lower(fact) = lower($fact)
              AND valid_to IS NULL
              AND id NOT LIKE $slotPrefix
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$project", project);
        cmd.Parameters.AddWithValue("$category", category);
        cmd.Parameters.AddWithValue("$fact", fact);
        cmd.Parameters.AddWithValue("$slotPrefix", $"mem:{project}:%:%");

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return (reader.GetInt64(0), reader.GetString(1), reader.IsDBNull(2) ? null : reader.GetString(2));
    }

    private async Task UpdateMemoryCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rowId,
        string id,
        string category,
        string fact,
        string updatedAt,
        string? expiresAt,
        string? relatedFiles,
        ReadOnlyMemory<float>? embedding,
        CancellationToken ct,
        bool incrementReuse = false,
        string? detailDocId = null)
    {
        var hlc = db.Clock.Next().Format();
        var factHash = TextFormatting.ComputeContentHash(id, category, fact);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = $"""
            UPDATE agent_memories
            SET category = $category,
                fact = $fact,
                updated_at = $updatedAt,
                expires_at = $expiresAt,
                related_files = $relatedFiles,
                slot_version = slot_version + 1,
                hlc = $hlc,
                device_id = $deviceId,
                parent_hash = $parentHash,
                detail_doc_id = COALESCE($detailDocId, detail_doc_id)
                {(incrementReuse ? ", reuse_count = reuse_count + 1" : "")}
            WHERE id = $id;
            """;
        cmd.Parameters.AddWithValue("$category", category);
        cmd.Parameters.AddWithValue("$fact", fact);
        cmd.Parameters.AddWithValue("$updatedAt", updatedAt);
        cmd.Parameters.AddWithValue("$expiresAt", (object?)expiresAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$relatedFiles", (object?)relatedFiles ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$hlc", hlc);
        cmd.Parameters.AddWithValue("$deviceId", db.DeviceId);
        cmd.Parameters.AddWithValue("$parentHash", factHash);
        cmd.Parameters.AddWithValue("$detailDocId", (object?)detailDocId ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$id", id);
        await cmd.ExecuteNonQueryAsync(ct);

        if (db.VectorEnabled)
        {
            if (embedding is { Length: KnowledgeDb.EmbeddingDimensions } vec)
            {
                await UpsertMemoryVectorCoreAsync(connection, transaction, rowId, vec, ct);
            }
            else
            {
                // Avoid stale vectors when updating text with --no-embed so embed(onlyMissing) re-indexes cleanly.
                await using var delVec = connection.CreateCommand();
                delVec.Transaction = transaction;
                delVec.CommandText = "DELETE FROM agent_memories_vec WHERE mem_rowid = $rowid;";
                delVec.Parameters.Add("$rowid", SqliteType.Integer).Value = rowId;
                await delVec.ExecuteNonQueryAsync(ct);
            }
        }
    }

    private async Task<long> InsertMemoryCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string id,
        string project,
        string category,
        string fact,
        string nowStr,
        string? expiresAt,
        string? relatedFiles,
        CancellationToken ct,
        string syncScope = "shared",
        string? detailDocId = null)
    {
        var hlc = db.Clock.Next().Format();
        var factHash = TextFormatting.ComputeContentHash(id, category, fact);
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO agent_memories (
                id, project, category, fact, created_at, updated_at, expires_at,
                valid_from, related_files, slot_version, hlc, device_id, sync_scope, parent_hash, detail_doc_id
            )
            VALUES (
                $id, $project, $category, $fact, $createdAt, $updatedAt, $expiresAt,
                $validFrom, $relatedFiles, 1, $hlc, $deviceId, $syncScope, $parentHash, $detailDocId
            );
            SELECT last_insert_rowid();
            """;
        cmd.Parameters.AddWithValue("$id", id);
        cmd.Parameters.AddWithValue("$project", project);
        cmd.Parameters.AddWithValue("$category", category);
        cmd.Parameters.AddWithValue("$fact", fact);
        cmd.Parameters.AddWithValue("$createdAt", nowStr);
        cmd.Parameters.AddWithValue("$updatedAt", nowStr);
        cmd.Parameters.AddWithValue("$expiresAt", (object?)expiresAt ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$validFrom", nowStr);
        cmd.Parameters.AddWithValue("$relatedFiles", (object?)relatedFiles ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$hlc", hlc);
        cmd.Parameters.AddWithValue("$deviceId", db.DeviceId);
        cmd.Parameters.AddWithValue("$syncScope", syncScope);
        cmd.Parameters.AddWithValue("$parentHash", factHash);
        cmd.Parameters.AddWithValue("$detailDocId", (object?)detailDocId ?? DBNull.Value);

        var scalar = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
    }

    private static async Task UpsertMemoryVectorCoreAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        long rowId,
        ReadOnlyMemory<float> embedding,
        CancellationToken ct)
    {
        var blob = MemoryMarshal.AsBytes(embedding.Span).ToArray();

        await using var del = connection.CreateCommand();
        del.Transaction = transaction;
        del.CommandText = "DELETE FROM agent_memories_vec WHERE mem_rowid = $rowid;";
        del.Parameters.Add("$rowid", SqliteType.Integer).Value = rowId;
        await del.ExecuteNonQueryAsync(ct);

        await using var ins = connection.CreateCommand();
        ins.Transaction = transaction;
        ins.CommandText = "INSERT INTO agent_memories_vec(mem_rowid, embedding) VALUES ($rowid, $vec);";
        ins.Parameters.Add("$rowid", SqliteType.Integer).Value = rowId;
        ins.Parameters.Add("$vec", SqliteType.Blob).Value = blob;
        await ins.ExecuteNonQueryAsync(ct);
    }

    private static async Task<List<(long RowId, MemoryItem Item, double Distance)>> FindVectorNeighborsAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        ReadOnlyMemory<float> queryEmbedding,
        string project,
        string nowStr,
        double maxDistance,
        int limit,
        CancellationToken ct)
    {
        var blob = MemoryMarshal.AsBytes(queryEmbedding.Span).ToArray();
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            SELECT m.rowid, m.id, m.project, m.category, m.fact, m.updated_at, m.expires_at, m.related_files, v.distance
            FROM (
                SELECT mem_rowid, distance
                FROM agent_memories_vec
                WHERE embedding MATCH $vec
                  AND k = $k
                ORDER BY distance
            ) v
            JOIN agent_memories m ON m.rowid = v.mem_rowid
            WHERE v.distance < $maxDistance
              AND m.valid_to IS NULL
              AND (m.expires_at IS NULL OR m.expires_at > $now)
              AND m.project IN ($project, 'global')
            ORDER BY v.distance ASC
            LIMIT $limit;
            """;
        cmd.Parameters.Add("$vec", SqliteType.Blob).Value = blob;
        cmd.Parameters.Add("$k", SqliteType.Integer).Value = Math.Max(limit * 4, 20);
        cmd.Parameters.Add("$maxDistance", SqliteType.Real).Value = maxDistance;
        cmd.Parameters.AddWithValue("$now", nowStr);
        cmd.Parameters.AddWithValue("$project", project);
        cmd.Parameters.Add("$limit", SqliteType.Integer).Value = limit;

        var list = new List<(long, MemoryItem, double)>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetString(1);
            var rawFact = reader.GetString(4);
            var updatedAt = reader.GetString(5);
            var relatedFiles = reader.IsDBNull(7) ? null : reader.GetString(7);
            var item = new MemoryItem(
                Id: id,
                Project: reader.GetString(2),
                Category: reader.GetString(3),
                Fact: ContentSecurityGuard.SanitizeMemoryFactForRead(id, rawFact),
                UpdatedAt: updatedAt,
                ExpiresAt: reader.IsDBNull(6) ? null : reader.GetString(6),
                RelatedFiles: relatedFiles,
                IsStale: ComputeStaleFlag(relatedFiles, updatedAt));
            list.Add((reader.GetInt64(0), item, reader.GetDouble(8)));
        }

        return list;
    }

    private async Task<IReadOnlyList<MemoryItem>> QueryFilteredMemoriesAsync(
        string? scopeProject,
        string? category,
        string? file,
        string? dateStart,
        string? dateEnd,
        string nowStr,
        int limit,
        bool includeHistory,
        CancellationToken ct)
    {
        await using var connection = db.OpenConnection(loadVec: false);
        await using var cmd = connection.CreateCommand();
        var activeFilter = includeHistory ? string.Empty : "\n  AND m.valid_to IS NULL";
        var sql = new StringBuilder($"""
            SELECT {MemorySelectColumns}
            FROM agent_memories m
            WHERE (m.expires_at IS NULL OR m.expires_at > $now){activeFilter}
            """);
        cmd.Parameters.AddWithValue("$now", nowStr);
        AppendScopeAndCategoryFilters(sql, cmd, scopeProject, category);
        AppendFileAndDateFilters(sql, cmd, file, dateStart, dateEnd);
        sql.Append("\nORDER BY m.updated_at DESC\nLIMIT $limit;");
        cmd.Parameters.Add("$limit", SqliteType.Integer).Value = limit;
        cmd.CommandText = sql.ToString();

        return await ReadMemoryItemsAsync(cmd, ct);
    }

    private async Task<IReadOnlyList<MemoryItem>> SearchMemoriesLexicalAsync(
        string query,
        string? scopeProject,
        string? category,
        string? file,
        string? dateStart,
        string? dateEnd,
        string nowStr,
        int limit,
        bool includeHistory,
        CancellationToken ct)
    {
        var terms = KnowledgeRepository.ParseQueryTerms(query);
        if (terms.Length == 0)
        {
            return [];
        }

        var hasPostFilter = scopeProject is not null || category is not null || file is not null || dateStart is not null || dateEnd is not null;
        var innerLimit = hasPostFilter ? Math.Max(limit * 6, 80) : Math.Max(limit * 2, 24);
        var activeFilter = includeHistory ? string.Empty : "\n  AND m.valid_to IS NULL";

        await using var connection = db.OpenConnection(loadVec: false);

        // Stage 1: Fast tokenized Dual-FTS5 (indexes project, category, fact, related_files)
        var tokAndExpr = KnowledgeRepository.BuildTokenizedFtsExpression(terms, useOr: false);
        IReadOnlyList<MemoryItem> results = tokAndExpr is not null
            ? await QueryMemoriesTokenizedFtsAsync(connection, tokAndExpr, scopeProject, category, file, dateStart, dateEnd, nowStr, activeFilter, innerLimit, limit, ct)
            : [];

        // Stage 2: Trigram FTS5 supplement for >=3-char mid-word substrings
        var allLong = terms.All(static t => t.Length >= 3);
        if (results.Count < limit && allLong)
        {
            var trigramHits = await QueryMemoriesTrigramFtsAsync(connection, KnowledgeRepository.BuildFtsPhraseExpression(terms), scopeProject, category, file, dateStart, dateEnd, nowStr, activeFilter, innerLimit, limit, ct);
            results = RankFusion.MergeUnique(results, trigramHits, static x => x.Id, limit);
        }

        // Stage 3: Relaxed OR fallback when strict AND returns 0 for multi-term queries
        if (results.Count == 0 && terms.Length >= 2)
        {
            var tokOrExpr = KnowledgeRepository.BuildTokenizedFtsExpression(terms, useOr: true);
            if (tokOrExpr is not null)
            {
                results = await QueryMemoriesTokenizedFtsAsync(connection, tokOrExpr, scopeProject, category, file, dateStart, dateEnd, nowStr, activeFilter, innerLimit, limit, ct);
            }
        }

        // Stage 4: Parameterized LIKE fallback for single <=2-char or 1-char mid-word misses
        if (results.Count == 0 && (terms.Length == 1 && terms[0].Length <= 2 || terms.Any(static t => t.Length == 1)))
        {
            results = await QueryMemoriesLikeFallbackAsync(connection, terms, scopeProject, category, file, dateStart, dateEnd, nowStr, activeFilter, limit, ct);
        }

        return results;
    }

    private static async Task<IReadOnlyList<MemoryItem>> QueryMemoriesTokenizedFtsAsync(
        SqliteConnection connection,
        string ftsExpr,
        string? scopeProject,
        string? category,
        string? file,
        string? dateStart,
        string? dateEnd,
        string nowStr,
        string activeFilter,
        int innerLimit,
        int limit,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        var sql = new StringBuilder($"""
            SELECT {MemorySelectColumns}
            FROM (
                SELECT rowid, rank
                FROM agent_memories_fts_tok
                WHERE agent_memories_fts_tok MATCH $fts
                ORDER BY rank
                LIMIT $innerLimit
            ) f
            JOIN agent_memories m ON m.rowid = f.rowid
            WHERE (m.expires_at IS NULL OR m.expires_at > $now){activeFilter}
            """);
        cmd.Parameters.AddWithValue("$fts", ftsExpr);
        cmd.Parameters.Add("$innerLimit", SqliteType.Integer).Value = innerLimit;
        cmd.Parameters.AddWithValue("$now", nowStr);
        AppendScopeAndCategoryFilters(sql, cmd, scopeProject, category);
        AppendFileAndDateFilters(sql, cmd, file, dateStart, dateEnd);
        sql.Append("\nORDER BY f.rank, m.updated_at DESC\nLIMIT $limit;");
        cmd.Parameters.Add("$limit", SqliteType.Integer).Value = limit;
        cmd.CommandText = sql.ToString();

        return await ReadMemoryItemsAsync(cmd, ct);
    }

    private static async Task<IReadOnlyList<MemoryItem>> QueryMemoriesTrigramFtsAsync(
        SqliteConnection connection,
        string ftsExpr,
        string? scopeProject,
        string? category,
        string? file,
        string? dateStart,
        string? dateEnd,
        string nowStr,
        string activeFilter,
        int innerLimit,
        int limit,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        var sql = new StringBuilder($"""
            SELECT {MemorySelectColumns}
            FROM (
                SELECT rowid, bm25(agent_memories_fts) AS rank
                FROM agent_memories_fts
                WHERE agent_memories_fts MATCH $fts
                ORDER BY rank
                LIMIT $innerLimit
            ) f
            JOIN agent_memories m ON m.rowid = f.rowid
            WHERE (m.expires_at IS NULL OR m.expires_at > $now){activeFilter}
            """);
        cmd.Parameters.AddWithValue("$fts", ftsExpr);
        cmd.Parameters.Add("$innerLimit", SqliteType.Integer).Value = innerLimit;
        cmd.Parameters.AddWithValue("$now", nowStr);
        AppendScopeAndCategoryFilters(sql, cmd, scopeProject, category);
        AppendFileAndDateFilters(sql, cmd, file, dateStart, dateEnd);
        sql.Append("\nORDER BY f.rank, m.updated_at DESC\nLIMIT $limit;");
        cmd.Parameters.Add("$limit", SqliteType.Integer).Value = limit;
        cmd.CommandText = sql.ToString();

        return await ReadMemoryItemsAsync(cmd, ct);
    }

    private static async Task<IReadOnlyList<MemoryItem>> QueryMemoriesLikeFallbackAsync(
        SqliteConnection connection,
        string[] terms,
        string? scopeProject,
        string? category,
        string? file,
        string? dateStart,
        string? dateEnd,
        string nowStr,
        string activeFilter,
        int limit,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        var sql = new StringBuilder($"""
            SELECT {MemorySelectColumns}
            FROM agent_memories m
            WHERE (m.expires_at IS NULL OR m.expires_at > $now){activeFilter}
            """);
        cmd.Parameters.AddWithValue("$now", nowStr);

        for (var i = 0; i < terms.Length; i++)
        {
            var paramName = $"$like{i}";
            sql.Append($"\nAND (m.fact LIKE {paramName} ESCAPE '\\' OR m.project LIKE {paramName} ESCAPE '\\' OR m.category LIKE {paramName} ESCAPE '\\' OR COALESCE(m.related_files, '') LIKE {paramName} ESCAPE '\\')");
            cmd.Parameters.AddWithValue(paramName, $"%{KnowledgeRepository.EscapeLike(terms[i])}%");
        }

        AppendScopeAndCategoryFilters(sql, cmd, scopeProject, category);
        AppendFileAndDateFilters(sql, cmd, file, dateStart, dateEnd);
        sql.Append("\nORDER BY m.updated_at DESC\nLIMIT $limit;");
        cmd.Parameters.Add("$limit", SqliteType.Integer).Value = limit;
        cmd.CommandText = sql.ToString();

        return await ReadMemoryItemsAsync(cmd, ct);
    }

    private async Task<IReadOnlyList<MemoryItem>> SearchMemoriesVectorAsync(
        ReadOnlyMemory<float> queryEmbedding,
        string? scopeProject,
        string? category,
        string? file,
        string? dateStart,
        string? dateEnd,
        string nowStr,
        int limit,
        CancellationToken ct)
    {
        var simd = await db.VectorIndex.SearchMemoriesAsync(queryEmbedding, scopeProject, category, file, dateStart, dateEnd, nowStr, limit, ct);
        if (simd is not null)
        {
            return simd;
        }

        var hasFilters = !string.IsNullOrWhiteSpace(scopeProject)
            || !string.IsNullOrWhiteSpace(category)
            || !string.IsNullOrWhiteSpace(file)
            || !string.IsNullOrWhiteSpace(dateStart)
            || !string.IsNullOrWhiteSpace(dateEnd);
        var fetchK = hasFilters ? Math.Max(limit * 4, 40) : limit;
        var blob = MemoryMarshal.AsBytes(queryEmbedding.Span).ToArray();

        await using var connection = db.OpenConnection(loadVec: true);
        await using var cmd = connection.CreateCommand();
        var sql = new StringBuilder($"""
            SELECT {MemorySelectColumns}
            FROM (
                SELECT mem_rowid, distance
                FROM agent_memories_vec
                WHERE embedding MATCH $vec
                  AND k = $k
                ORDER BY distance
            ) v
            JOIN agent_memories m ON m.rowid = v.mem_rowid
            WHERE v.distance < $maxDistance
              AND m.valid_to IS NULL
              AND (m.expires_at IS NULL OR m.expires_at > $now)
            """);

        cmd.Parameters.Add("$vec", SqliteType.Blob).Value = blob;
        cmd.Parameters.Add("$k", SqliteType.Integer).Value = fetchK;
        cmd.Parameters.Add("$maxDistance", SqliteType.Real).Value = VectorRecallDistanceThreshold;
        cmd.Parameters.AddWithValue("$now", nowStr);
        AppendScopeAndCategoryFilters(sql, cmd, scopeProject, category);
        AppendFileAndDateFilters(sql, cmd, file, dateStart, dateEnd);
        sql.Append("\nORDER BY v.distance ASC\nLIMIT $limit;");
        cmd.Parameters.Add("$limit", SqliteType.Integer).Value = limit;
        cmd.CommandText = sql.ToString();

        return await ReadMemoryItemsAsync(cmd, ct);
    }

    private static async Task<IReadOnlyList<MemoryItem>> ReadMemoryItemsAsync(SqliteCommand cmd, CancellationToken ct)
    {
        var results = new List<MemoryItem>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetString(0);
            var rawFact = reader.GetString(3);
            var updatedAt = reader.GetString(4);
            var relatedFiles = reader.FieldCount > 6 && !reader.IsDBNull(6) ? reader.GetString(6) : null;
            var validTo = reader.FieldCount > 7 && !reader.IsDBNull(7) ? reader.GetString(7) : null;
            var supersededBy = reader.FieldCount > 8 && !reader.IsDBNull(8) ? reader.GetString(8) : null;
            results.Add(new MemoryItem(
                Id: id,
                Project: reader.GetString(1),
                Category: reader.GetString(2),
                Fact: ContentSecurityGuard.SanitizeMemoryFactForRead(id, rawFact),
                UpdatedAt: updatedAt,
                ExpiresAt: reader.IsDBNull(5) ? null : reader.GetString(5),
                RelatedFiles: relatedFiles,
                IsStale: ComputeStaleFlag(relatedFiles, updatedAt),
                ValidTo: validTo,
                SupersededBy: supersededBy));
        }

        return results;
    }

    internal static IReadOnlyList<MemoryItem> RefreshStaleFlags(IReadOnlyList<MemoryItem> items)
    {
        if (items.Count == 0)
        {
            return items;
        }

        List<MemoryItem>? updated = null;
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (string.IsNullOrWhiteSpace(item.RelatedFiles))
            {
                updated?.Add(item);
                continue;
            }

            var freshStale = ComputeStaleFlag(item.RelatedFiles, item.UpdatedAt);
            if (freshStale == item.IsStale)
            {
                updated?.Add(item);
                continue;
            }

            if (updated is null)
            {
                updated = new List<MemoryItem>(items.Count);
                for (var j = 0; j < i; j++)
                {
                    updated.Add(items[j]);
                }
            }

            updated.Add(item with { IsStale = freshStale });
        }

        return updated ?? items;
    }

    internal static IReadOnlyList<MemoryItem> RefreshStaleAndExpiry(IReadOnlyList<MemoryItem> items, string nowStr)
    {
        if (items.Count == 0)
        {
            return items;
        }

        var hasExpired = false;
        for (var i = 0; i < items.Count; i++)
        {
            if (items[i].ExpiresAt is { } exp && string.CompareOrdinal(exp, nowStr) <= 0)
            {
                hasExpired = true;
                break;
            }
        }

        if (!hasExpired)
        {
            return RefreshStaleFlags(items);
        }

        var live = new List<MemoryItem>(items.Count);
        for (var i = 0; i < items.Count; i++)
        {
            var item = items[i];
            if (item.ExpiresAt is { } exp && string.CompareOrdinal(exp, nowStr) <= 0)
            {
                continue;
            }

            live.Add(string.IsNullOrWhiteSpace(item.RelatedFiles)
                ? item
                : item with { IsStale = ComputeStaleFlag(item.RelatedFiles, item.UpdatedAt) });
        }

        return live;
    }

    internal static ProjectContextResult RefreshStaleAndExpiry(ProjectContextResult ctx, string nowStr)
    {
        var cp = RefreshStaleAndExpiry(ctx.ActiveCheckpoints, nowStr);
        var gp = RefreshStaleAndExpiry(ctx.GlobalPreferences, nowStr);
        var ht = RefreshStaleAndExpiry(ctx.ActiveHandoffsAndTodos, nowStr);
        var dg = RefreshStaleAndExpiry(ctx.ProjectDecisionsAndGotchas, nowStr);

        if (ReferenceEquals(cp, ctx.ActiveCheckpoints)
            && ReferenceEquals(gp, ctx.GlobalPreferences)
            && ReferenceEquals(ht, ctx.ActiveHandoffsAndTodos)
            && ReferenceEquals(dg, ctx.ProjectDecisionsAndGotchas))
        {
            return ctx;
        }

        return new ProjectContextResult(ctx.Project, cp, gp, ht, dg);
    }

    internal static bool? ComputeStaleFlag(string? relatedFiles, string updatedAtIso)
    {
        if (string.IsNullOrWhiteSpace(relatedFiles))
        {
            return null;
        }

        if (!DateTimeOffset.TryParse(
                updatedAtIso,
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
                out var updatedAt))
        {
            return null;
        }

        var threshold = updatedAt.UtcDateTime.AddSeconds(1);
        var checkedAny = false;

        foreach (var rawPath in relatedFiles.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                // File.GetLastWriteTimeUtc returns 1601-01-01Z when missing (1 OS syscall instead of Exists + Stat).
                var writeTime = File.GetLastWriteTimeUtc(rawPath);
                if (writeTime.Year <= 1601)
                {
                    continue;
                }

                checkedAny = true;
                if (writeTime > threshold)
                {
                    return true;
                }
            }
            catch (IOException)
            {
                // Ignore transient filesystem errors.
            }
            catch (UnauthorizedAccessException)
            {
                // Ignore inaccessible paths.
            }
        }

        return checkedAny ? false : null;
    }

    private static void AppendScopeAndCategoryFilters(
        StringBuilder sql,
        SqliteCommand cmd,
        string? scopeProject,
        string? category)
    {
        if (scopeProject is "global")
        {
            sql.Append("\nAND m.project = 'global'");
        }
        else if (!string.IsNullOrWhiteSpace(scopeProject))
        {
            sql.Append("\nAND m.project IN ($project, 'global')");
            cmd.Parameters.AddWithValue("$project", scopeProject);
        }

        if (string.IsNullOrWhiteSpace(category))
        {
            return;
        }

        sql.Append("\nAND m.category = $category");
        cmd.Parameters.AddWithValue("$category", category);
    }

    private static string? NormalizeFileFilter(string? file)
        => string.IsNullOrWhiteSpace(file) ? null : file.Trim().Replace('\\', '/');

    private static void AppendFileAndDateFilters(
        StringBuilder sql,
        SqliteCommand cmd,
        string? file,
        string? dateStart,
        string? dateEnd)
    {
        if (!string.IsNullOrWhiteSpace(file))
        {
            var norm = file.Replace('\\', '/').ToLowerInvariant();
            sql.Append("""

                AND (
                    INSTR(',' || replace(replace(replace(lower(COALESCE(m.related_files, '')), '\', '/'), ';', ','), ' ', '') || ',', ',' || $file || ',') > 0
                    OR INSTR(',' || replace(replace(replace(lower(COALESCE(m.related_files, '')), '\', '/'), ';', ','), ' ', '') || ',', '/' || $file || ',') > 0
                )
                """);
            cmd.Parameters.AddWithValue("$file", norm);
        }

        if (!string.IsNullOrWhiteSpace(dateStart))
        {
            sql.Append("\nAND m.updated_at >= $dateStart");
            cmd.Parameters.AddWithValue("$dateStart", dateStart);
        }

        if (!string.IsNullOrWhiteSpace(dateEnd))
        {
            sql.Append("\nAND m.updated_at <= $dateEnd");
            cmd.Parameters.AddWithValue("$dateEnd", dateEnd);
        }
    }

    private static string? ResolveRecallProjectFilter(string? project)
    {
        if (string.IsNullOrWhiteSpace(project))
        {
            return null;
        }

        var trimmed = project.Trim();
        return trimmed == "*" ? null : NormalizeProject(trimmed);
    }

    private static string? ComputeExpiresAt(string normalizedCategory, int? ttlDays, DateTimeOffset now)
    {
        if (ttlDays.HasValue)
        {
            if (ttlDays.Value < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(ttlDays), ttlDays.Value, "ttl_days must be >= 0 (0 means permanent).");
            }

            if (ttlDays.Value == 0)
            {
                return null;
            }

            return KnowledgeRepository.FormatUtc(now.AddDays(Math.Min(ttlDays.Value, 3650)));
        }

        return normalizedCategory switch
        {
            "checkpoint" => KnowledgeRepository.FormatUtc(now.AddDays(DefaultCheckpointTtlDays)),
            "handoff" or "todo" => KnowledgeRepository.FormatUtc(now.AddDays(DefaultTransientTtlDays)),
            _ => null
        };
    }
}
