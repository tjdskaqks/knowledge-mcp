using System.Text.Encodings.Web;
using System.Text.Json;
using KnowledgeMcp.Serialization;
using KnowledgeMcp.Storage;
using KnowledgeMcp.Sync;

namespace KnowledgeMcp.Maintenance;

public sealed record DuplicateMemoryGroup(
    string ContentHash,
    string CanonicalId,
    IReadOnlyList<string> DuplicateIds);

public sealed record ConsolidationReport(
    bool DryRun,
    string? SnapshotPath,
    int ExpiredArchived,
    int StaleRelatedFilesFound,
    int OrphanDocVectorsCleaned,
    int OrphanMemoryVectorsCleaned,
    int DuplicateGroupsFound,
    IReadOnlyList<DuplicateMemoryGroup> DuplicateGroups);

/// <summary>
/// Offline deterministic maintenance pass (`KnowledgeMcp consolidate`):
/// - Archives expired TTL memories (preserving history via superseded_by = 'expired:ttl')
/// - Reports broken/missing related_files paths (stale tagging without deleting memories)
/// - Cleans orphan vectors in docs_vec / memories_vec
/// - Reports duplicate content-hash memory groups
/// Zero LLM calls on the default deterministic path; dry-run never mutates SQLite.
/// </summary>
public static class ConsolidationService
{
    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = KnowledgeJsonContext.Default
    };

    public static string SerializeReportJson(ConsolidationReport report)
        => JsonSerializer.Serialize(report, PrettyJsonOptions);

    public static async Task<ConsolidationReport> RunAsync(
        KnowledgeDb db,
        bool dryRun = true,
        string? workspaceRoot = null,
        CancellationToken ct = default)
    {
        string? snapshotPath = null;
        if (!dryRun)
        {
            snapshotPath = db.CreateOnlineSnapshot($".pre-consolidate-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.bak");
        }

        var nowIso = KnowledgeRepository.FormatUtc(DateTimeOffset.UtcNow);
        var expiredArchived = 0;
        var staleRelatedFilesFound = 0;
        var orphanDocVecs = 0;
        var orphanMemVecs = 0;
        var duplicateGroups = new List<DuplicateMemoryGroup>();

        await using var conn = db.OpenConnection(loadVec: false);
        using var tx = dryRun ? null : conn.BeginTransaction(deferred: false);

        // 1. Archive expired TTL memories (lossless: valid_to + superseded_by = 'expired:ttl')
        var expiredIds = new List<string>();
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                SELECT id FROM agent_memories
                WHERE deleted_at IS NULL
                  AND (valid_to IS NULL OR valid_to = '{KnowledgeDb.MaxValidityTs}')
                  AND expires_at IS NOT NULL
                  AND expires_at <= $now;
                """;
            cmd.Parameters.AddWithValue("$now", nowIso);
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                expiredIds.Add(r.GetString(0));
            }
        }

        expiredArchived = expiredIds.Count;
        if (!dryRun && expiredIds.Count > 0)
        {
            foreach (var id in expiredIds)
            {
                await using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE agent_memories
                    SET deleted_at = $now,
                        valid_to = $now,
                        superseded_by = COALESCE(superseded_by, 'expired:ttl'),
                        updated_at = $now,
                        slot_version = slot_version + 1,
                        hlc = $hlc
                    WHERE id = $id;
                    """;
                upd.Parameters.AddWithValue("$now", nowIso);
                upd.Parameters.AddWithValue("$hlc", db.Clock.Next().Format());
                upd.Parameters.AddWithValue("$id", id);
                await upd.ExecuteNonQueryAsync(ct);
            }
        }

        // 2. Scan active memories for broken related_files & duplicate content hashes
        var hashBuckets = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"""
                SELECT id, fact, related_files
                FROM agent_memories
                WHERE deleted_at IS NULL
                  AND (valid_to IS NULL OR valid_to = '{KnowledgeDb.MaxValidityTs}')
                ORDER BY updated_at DESC;
                """;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                var id = r.GetString(0);
                var fact = r.GetString(1);
                var relFiles = r.IsDBNull(2) ? null : r.GetString(2);

                if (!string.IsNullOrWhiteSpace(relFiles))
                {
                    var parts = relFiles.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                    foreach (var p in parts)
                    {
                        var resolved = Path.IsPathRooted(p)
                            ? p
                            : !string.IsNullOrWhiteSpace(workspaceRoot)
                                ? Path.Combine(workspaceRoot, p)
                                : null;
                        if (resolved is not null && !File.Exists(resolved) && !Directory.Exists(resolved))
                        {
                            staleRelatedFilesFound++;
                            break;
                        }
                    }
                }

                var h = OpLogSyncService.ComputeMemoryContentHash(fact);
                if (!hashBuckets.TryGetValue(h, out var list))
                {
                    list = [];
                    hashBuckets[h] = list;
                }
                list.Add(id);
            }
        }

        foreach (var (hash, ids) in hashBuckets)
        {
            if (ids.Count > 1)
            {
                duplicateGroups.Add(new DuplicateMemoryGroup(hash, ids[0], ids.Skip(1).ToArray()));
            }
        }

        // 3. Clean orphan vectors in docs_vec_meta / memories_vec_meta (if vec tables exist)
        orphanDocVecs = await CleanOrphanVectorsAsync(conn, tx, "docs_vec_meta", "knowledge_docs", dryRun, ct);
        orphanMemVecs = await CleanOrphanVectorsAsync(conn, tx, "memories_vec_meta", "agent_memories", dryRun, ct);

        tx?.Commit();

        return new ConsolidationReport(
            DryRun: dryRun,
            SnapshotPath: snapshotPath,
            ExpiredArchived: expiredArchived,
            StaleRelatedFilesFound: staleRelatedFilesFound,
            OrphanDocVectorsCleaned: orphanDocVecs,
            OrphanMemoryVectorsCleaned: orphanMemVecs,
            DuplicateGroupsFound: duplicateGroups.Count,
            DuplicateGroups: duplicateGroups);
    }

    private static async Task<int> CleanOrphanVectorsAsync(
        Microsoft.Data.Sqlite.SqliteConnection conn,
        Microsoft.Data.Sqlite.SqliteTransaction? tx,
        string vecMetaTable,
        string sourceTable,
        bool dryRun,
        CancellationToken ct)
    {
        await using (var chk = conn.CreateCommand())
        {
            chk.Transaction = tx;
            chk.CommandText = "SELECT 1 FROM sqlite_master WHERE type='table' AND name=$t LIMIT 1;";
            chk.Parameters.AddWithValue("$t", vecMetaTable);
            if (await chk.ExecuteScalarAsync(ct) is null)
            {
                return 0;
            }
        }

        int count;
        await using (var cnt = conn.CreateCommand())
        {
            cnt.Transaction = tx;
            cnt.CommandText = $"SELECT COUNT(*) FROM {vecMetaTable} WHERE id NOT IN (SELECT id FROM {sourceTable});";
            count = Convert.ToInt32(await cnt.ExecuteScalarAsync(ct));
        }

        if (!dryRun && count > 0)
        {
            await using var del = conn.CreateCommand();
            del.Transaction = tx;
            del.CommandText = $"DELETE FROM {vecMetaTable} WHERE id NOT IN (SELECT id FROM {sourceTable});";
            await del.ExecuteNonQueryAsync(ct);
        }

        return count;
    }
}
