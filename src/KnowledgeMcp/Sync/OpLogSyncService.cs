using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Security;
using KnowledgeMcp.Serialization;
using KnowledgeMcp.Storage;
using Microsoft.Data.Sqlite;

namespace KnowledgeMcp.Sync;

public sealed record SyncOpRecord(
    string OpId,
    int SchemaVersion,
    string DeviceId,
    string Hlc,
    string EntityType,
    string EntityId,
    string Action,
    int SlotVersion,
    string? ParentHash,
    string SyncScope,
    string? Project = null,
    string? Category = null,
    string? Fact = null,
    string? RelatedFiles = null,
    string? ExpiresAt = null,
    string? ValidFrom = null,
    string? ValidTo = null,
    string? DetailDocId = null,
    bool Pinned = false,
    int ReuseCount = 0,
    string? Title = null,
    string? Tags = null,
    string? BodyMd = null,
    string? TimestampUtc = null,
    string? SupersededBy = null,
    string? ContentHash = null);

public sealed record SyncReport(
    string DeviceId,
    string SyncDirectory,
    bool DryRun,
    string? SnapshotPath,
    int ExportedOps,
    int Added,
    int Updated,
    int Deduped,
    int Tombstoned,
    int SkippedStale,
    int SkippedAlreadyApplied,
    int Conflicts,
    int RejectedSecurity);

public sealed record SyncDriftReport(
    string DeviceId,
    string SyncDirectory,
    string LocalStateHash,
    bool InSync,
    SyncReport DryRunReport);

/// <summary>
/// Per-device append-only JSONL Op-Log synchronization with HLC, slot_version CAS, parent_hash branch conflict isolation,
/// tombstone propagation, pre-sync online snapshot, dry-run report, optional AEAD encryption, unified note sync, and full ContentSecurityGuard re-validation.
/// Zero network APIs; FTS5 and embeddings are excluded from sync bundles and rebuilt locally.
/// </summary>
public static class OpLogSyncService
{
    private static readonly JsonSerializerOptions LineJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = KnowledgeJsonContext.Default
    };

    private static readonly JsonSerializerOptions PrettyJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = KnowledgeJsonContext.Default
    };

    public static string SerializeReportJson(SyncReport report)
        => JsonSerializer.Serialize(report, PrettyJsonOptions);

    public static string SerializeDriftReportJson(SyncDriftReport report)
        => JsonSerializer.Serialize(report, PrettyJsonOptions);

    public static string ComputeDocContentHash(string title, string bodyMd)
    {
        var normTitle = (title ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        var normBody = (bodyMd ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        return TextFormatting.ComputeContentHash("doc", normTitle, normBody);
    }

    public static async Task<string> ComputeLocalStateHashAsync(KnowledgeDb db, CancellationToken ct = default)
    {
        var hashes = new List<string>();
        await using var conn = db.OpenConnection(loadVec: false);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"""
                SELECT fact FROM agent_memories
                WHERE sync_scope = 'shared' AND deleted_at IS NULL
                  AND (valid_to IS NULL OR valid_to = '{KnowledgeDb.MaxValidityTs}');
                """;
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                hashes.Add("m:" + ComputeMemoryContentHash(r.GetString(0)));
            }
        }

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT title, body_md FROM knowledge_docs WHERE kind = 'note';";
            await using var r = await cmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                hashes.Add("d:" + ComputeDocContentHash(r.GetString(0), r.GetString(1)));
            }
        }

        hashes.Sort(StringComparer.Ordinal);
        return TextFormatting.ComputeContentHash("state", "v1", string.Join("|", hashes));
    }

    public static async Task<SyncDriftReport> CheckSyncDriftAsync(
        KnowledgeDb db,
        string syncDirectory,
        string? passphrase = null,
        CancellationToken ct = default)
    {
        var stateHash = await ComputeLocalStateHashAsync(db, ct);
        var dry = await SyncAsync(db, syncDirectory, dryRun: true, passphrase: passphrase, ct: ct);
        var inSync = dry.ExportedOps == 0 && dry.Added == 0 && dry.Updated == 0 && dry.Tombstoned == 0 && dry.Conflicts == 0;
        return new SyncDriftReport(db.DeviceId, dry.SyncDirectory, stateHash, inSync, dry);
    }

    public static async Task<SyncReport> SyncAsync(
        KnowledgeDb db,
        string syncDirectory,
        bool dryRun = false,
        string? passphrase = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(syncDirectory))
        {
            throw new ArgumentException("Sync directory must not be empty.", nameof(syncDirectory));
        }

        var fullSyncDir = Path.GetFullPath(syncDirectory);
        if (!dryRun)
        {
            Directory.CreateDirectory(fullSyncDir);
        }

        string? snapshotPath = null;
        if (!dryRun)
        {
            snapshotPath = db.CreateOnlineSnapshot($".pre-sync-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}.bak");
        }

        // 1. Export local shared memories & notes to this device's append-only oplog-<deviceId>.jsonl
        var exportedOps = await ExportLocalOpsAsync(db, fullSyncDir, dryRun, passphrase, ct);

        // 2. Replay all oplog-*.jsonl files in syncDirectory in HLC order
        var added = 0;
        var updated = 0;
        var deduped = 0;
        var tombstoned = 0;
        var skippedStale = 0;
        var skippedAlreadyApplied = 0;
        var conflicts = 0;
        var rejectedSecurity = 0;

        if (Directory.Exists(fullSyncDir))
        {
            var opFiles = Directory.EnumerateFiles(fullSyncDir, "oplog-*.jsonl", SearchOption.TopDirectoryOnly)
                .OrderBy(static p => p, StringComparer.OrdinalIgnoreCase)
                .ToArray();

            var pendingOps = new List<SyncOpRecord>();
            foreach (var file in opFiles)
            {
                ct.ThrowIfCancellationRequested();
                foreach (var rawLine in await File.ReadAllLinesAsync(file, Encoding.UTF8, ct))
                {
                    var line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line))
                    {
                        continue;
                    }

                    if (OpLogEncryption.IsEncryptedLine(line))
                    {
                        if (!OpLogEncryption.TryDecryptLine(line, passphrase, out var decrypted))
                        {
                            rejectedSecurity++;
                            continue;
                        }
                        line = decrypted;
                    }

                    try
                    {
                        var op = JsonSerializer.Deserialize<SyncOpRecord>(line, LineJsonOptions);
                        if (op is not null && !string.IsNullOrWhiteSpace(op.OpId) && !string.IsNullOrWhiteSpace(op.EntityId))
                        {
                            pendingOps.Add(op);
                        }
                    }
                    catch (JsonException)
                    {
                        rejectedSecurity++;
                    }
                }
            }

            // Sort deterministically by HLC then OpId
            pendingOps.Sort(static (a, b) =>
            {
                var byHlc = HlcTimestamp.CompareStrings(a.Hlc, b.Hlc);
                return byHlc != 0 ? byHlc : string.Compare(a.OpId, b.OpId, StringComparison.Ordinal);
            });

            await using var conn = db.OpenConnection(loadVec: false);
            using var tx = dryRun ? null : conn.BeginTransaction(deferred: false);

            foreach (var op in pendingOps)
            {
                ct.ThrowIfCancellationRequested();

                if (await IsOpAppliedAsync(conn, tx, op.OpId, ct))
                {
                    skippedAlreadyApplied++;
                    continue;
                }

                if (string.Equals(op.SyncScope, "local_only", StringComparison.OrdinalIgnoreCase))
                {
                    skippedStale++;
                    continue;
                }

                if (HlcTimestamp.TryParse(op.Hlc, out var remoteHlc))
                {
                    db.Clock.Receive(remoteHlc);
                }

                if (string.Equals(op.EntityType, "memory", StringComparison.OrdinalIgnoreCase))
                {
                    var outcome = await ReplayMemoryOpAsync(conn, tx, op, dryRun, ct);
                    switch (outcome)
                    {
                        case ReplayOutcome.Added: added++; break;
                        case ReplayOutcome.Updated: updated++; break;
                        case ReplayOutcome.Deduped: deduped++; break;
                        case ReplayOutcome.Tombstoned: tombstoned++; break;
                        case ReplayOutcome.SkippedStale: skippedStale++; break;
                        case ReplayOutcome.Conflict: conflicts++; break;
                        case ReplayOutcome.RejectedSecurity: rejectedSecurity++; break;
                    }

                    if (!dryRun && outcome != ReplayOutcome.RejectedSecurity)
                    {
                        await MarkOpAppliedAsync(conn, tx!, op, ct);
                    }
                }
                else if (string.Equals(op.EntityType, "doc", StringComparison.OrdinalIgnoreCase))
                {
                    var outcome = await ReplayDocOpAsync(conn, tx, op, dryRun, ct);
                    switch (outcome)
                    {
                        case ReplayOutcome.Added: added++; break;
                        case ReplayOutcome.Updated: updated++; break;
                        case ReplayOutcome.Deduped: deduped++; break;
                        case ReplayOutcome.RejectedSecurity: rejectedSecurity++; break;
                    }

                    if (!dryRun && outcome != ReplayOutcome.RejectedSecurity)
                    {
                        await MarkOpAppliedAsync(conn, tx!, op, ct);
                    }
                }
            }

            tx?.Commit();
        }

        return new SyncReport(
            DeviceId: db.DeviceId,
            SyncDirectory: fullSyncDir,
            DryRun: dryRun,
            SnapshotPath: snapshotPath,
            ExportedOps: exportedOps,
            Added: added,
            Updated: updated,
            Deduped: deduped,
            Tombstoned: tombstoned,
            SkippedStale: skippedStale,
            SkippedAlreadyApplied: skippedAlreadyApplied,
            Conflicts: conflicts,
            RejectedSecurity: rejectedSecurity);
    }

    private enum ReplayOutcome
    {
        Added,
        Updated,
        Deduped,
        Tombstoned,
        SkippedStale,
        Conflict,
        RejectedSecurity
    }

    /// <summary>
    /// Computes a deterministic content hash for a memory fact (line-ending & outer-whitespace normalized).
    /// Used to deduplicate identical memories whose entityIds diverged across devices before Op-Log sync.
    /// </summary>
    public static string ComputeMemoryContentHash(string fact)
    {
        var normalized = (fact ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Trim();
        return TextFormatting.ComputeContentHash("memory", "fact", normalized);
    }

    private static bool IsSupersededHistory(string? validTo, string? supersededBy)
        => !string.IsNullOrWhiteSpace(supersededBy)
           || (!string.IsNullOrWhiteSpace(validTo)
               && !string.Equals(validTo, KnowledgeDb.MaxValidityTs, StringComparison.Ordinal));

    private static async Task<int> ExportLocalOpsAsync(
        KnowledgeDb db,
        string syncDir,
        bool dryRun,
        string? passphrase,
        CancellationToken ct)
    {
        var ownLogPath = Path.Combine(syncDir, $"oplog-{db.DeviceId}.jsonl");
        var alreadyEmittedKeys = new HashSet<string>(StringComparer.Ordinal);
        if (File.Exists(ownLogPath))
        {
            foreach (var rawLine in await File.ReadAllLinesAsync(ownLogPath, Encoding.UTF8, ct))
            {
                var line = rawLine.Trim();
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                if (OpLogEncryption.IsEncryptedLine(line))
                {
                    if (!OpLogEncryption.TryDecryptLine(line, passphrase, out line))
                    {
                        continue;
                    }
                }

                try
                {
                    var prev = JsonSerializer.Deserialize<SyncOpRecord>(line, LineJsonOptions);
                    if (prev is not null)
                    {
                        alreadyEmittedKeys.Add($"{prev.EntityType}|{prev.EntityId}|{prev.Action}|{prev.SlotVersion}|{prev.ParentHash}");
                    }
                }
                catch (JsonException)
                {
                    // Ignore malformed line.
                }
            }
        }

        var toAppend = new List<SyncOpRecord>();
        await using var conn = db.OpenConnection(loadVec: false);

        // Export shared memories (including tombstoned and expired rows so deletions/expirations propagate)
        var nowUtc = DateTimeOffset.UtcNow;
        var nowIso = KnowledgeRepository.FormatUtc(nowUtc);
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id, project, category, fact, related_files, expires_at, valid_from, valid_to,
                       slot_version, hlc, sync_scope, deleted_at, parent_hash, reuse_count, pinned, detail_doc_id, updated_at, superseded_by
                FROM agent_memories
                WHERE sync_scope = 'shared'
                ORDER BY updated_at ASC;
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetString(0);
                var fact = reader.GetString(3);
                if (ContentSecurityGuard.DetectMemoryThreat(fact) is not null)
                {
                    continue; // Never emit secrets/injections into sync op-log
                }

                var expiresAt = reader.IsDBNull(5) ? null : reader.GetString(5);
                var deletedAt = reader.IsDBNull(11) ? null : reader.GetString(11);
                var isExpired = deletedAt is null
                    && !string.IsNullOrWhiteSpace(expiresAt)
                    && string.Compare(expiresAt, nowIso, StringComparison.Ordinal) <= 0;
                var effectiveDeletedAt = deletedAt ?? (isExpired ? expiresAt : null);
                var action = effectiveDeletedAt is not null ? "tombstone" : "upsert";
                var slotVersion = reader.GetInt32(8) + (isExpired ? 1 : 0);
                var factHash = TextFormatting.ComputeContentHash(id, reader.GetString(2), fact);
                var parentHash = reader.IsDBNull(12) ? factHash : reader.GetString(12);
                var dedupKey = $"memory|{id}|{action}|{slotVersion}|{parentHash}";
                if (alreadyEmittedKeys.Contains(dedupKey))
                {
                    continue;
                }

                var hlc = isExpired || reader.IsDBNull(9) ? db.Clock.Next().Format() : reader.GetString(9);
                var supersededBy = reader.IsDBNull(17) ? (isExpired ? "expired:ttl" : null) : reader.GetString(17);
                toAppend.Add(new SyncOpRecord(
                    OpId: UlidGenerator.NewUlid(),
                    SchemaVersion: KnowledgeDb.CurrentSchemaVersion,
                    DeviceId: db.DeviceId,
                    Hlc: hlc,
                    EntityType: "memory",
                    EntityId: id,
                    Action: action,
                    SlotVersion: slotVersion,
                    ParentHash: parentHash,
                    SyncScope: "shared",
                    Project: reader.GetString(1),
                    Category: reader.GetString(2),
                    Fact: fact,
                    RelatedFiles: reader.IsDBNull(4) ? null : reader.GetString(4),
                    ExpiresAt: expiresAt,
                    ValidFrom: reader.IsDBNull(6) ? null : reader.GetString(6),
                    ValidTo: isExpired ? effectiveDeletedAt : (reader.IsDBNull(7) ? null : reader.GetString(7)),
                    DetailDocId: reader.IsDBNull(15) ? null : reader.GetString(15),
                    Pinned: reader.GetInt32(14) != 0,
                    ReuseCount: reader.GetInt32(13),
                    TimestampUtc: effectiveDeletedAt ?? reader.GetString(16),
                    SupersededBy: supersededBy,
                    ContentHash: ComputeMemoryContentHash(fact)));
            }
        }

        // v2.9.1 Backfill: emit retroactive tombstones for expired memories that were previously hard-purged
        // (present in oplog-*.jsonl with expiresAt <= now, no tombstone yet in any oplog).
        if (Directory.Exists(syncDir))
        {
            var tombstonedKeys = new HashSet<string>(StringComparer.Ordinal);
            var expiredCandidates = new List<SyncOpRecord>();
            foreach (var file in Directory.EnumerateFiles(syncDir, "oplog-*.jsonl", SearchOption.TopDirectoryOnly))
            {
                foreach (var rawLine in await File.ReadAllLinesAsync(file, Encoding.UTF8, ct))
                {
                    var line = rawLine.Trim();
                    if (string.IsNullOrEmpty(line)) continue;
                    if (OpLogEncryption.IsEncryptedLine(line) && !OpLogEncryption.TryDecryptLine(line, passphrase, out line)) continue;
                    try
                    {
                        var rec = JsonSerializer.Deserialize<SyncOpRecord>(line, LineJsonOptions);
                        if (rec is null || !string.Equals(rec.EntityType, "memory", StringComparison.OrdinalIgnoreCase)) continue;
                        var ch = !string.IsNullOrWhiteSpace(rec.ContentHash)
                            ? rec.ContentHash
                            : (!string.IsNullOrWhiteSpace(rec.Fact) ? ComputeMemoryContentHash(rec.Fact) : null);
                        if (string.Equals(rec.Action, "tombstone", StringComparison.OrdinalIgnoreCase))
                        {
                            tombstonedKeys.Add("id:" + rec.EntityId);
                            if (ch is not null) tombstonedKeys.Add("ch:" + ch);
                        }
                        else if (!string.IsNullOrWhiteSpace(rec.ExpiresAt)
                            && string.Compare(rec.ExpiresAt, nowIso, StringComparison.Ordinal) <= 0
                            && !IsSupersededHistory(rec.ValidTo, rec.SupersededBy))
                        {
                            expiredCandidates.Add(rec);
                        }
                    }
                    catch (JsonException) { }
                }
            }

            foreach (var emitted in toAppend)
            {
                if (string.Equals(emitted.Action, "tombstone", StringComparison.OrdinalIgnoreCase))
                {
                    tombstonedKeys.Add("id:" + emitted.EntityId);
                    if (!string.IsNullOrWhiteSpace(emitted.ContentHash)) tombstonedKeys.Add("ch:" + emitted.ContentHash);
                }
            }

            foreach (var cand in expiredCandidates)
            {
                var ch = !string.IsNullOrWhiteSpace(cand.ContentHash)
                    ? cand.ContentHash
                    : (!string.IsNullOrWhiteSpace(cand.Fact) ? ComputeMemoryContentHash(cand.Fact) : null);
                if (tombstonedKeys.Contains("id:" + cand.EntityId) || (ch is not null && tombstonedKeys.Contains("ch:" + ch)))
                {
                    continue;
                }

                tombstonedKeys.Add("id:" + cand.EntityId);
                if (ch is not null) tombstonedKeys.Add("ch:" + ch);

                toAppend.Add(new SyncOpRecord(
                    OpId: UlidGenerator.NewUlid(),
                    SchemaVersion: KnowledgeDb.CurrentSchemaVersion,
                    DeviceId: db.DeviceId,
                    Hlc: db.Clock.Next().Format(),
                    EntityType: "memory",
                    EntityId: cand.EntityId,
                    Action: "tombstone",
                    SlotVersion: Math.Max(1, cand.SlotVersion) + 1,
                    ParentHash: cand.ParentHash,
                    SyncScope: "shared",
                    Project: cand.Project,
                    Category: cand.Category,
                    Fact: cand.Fact,
                    ExpiresAt: cand.ExpiresAt,
                    ValidFrom: cand.ValidFrom,
                    ValidTo: cand.ExpiresAt,
                    TimestampUtc: cand.ExpiresAt,
                    SupersededBy: "expired:ttl",
                    ContentHash: ch));
            }
        }

        // Export local notes (kind='note') into the same per-device Op-Log (unified transport)
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                SELECT id, title, tags, body_md, published_at
                FROM knowledge_docs
                WHERE kind = 'note'
                ORDER BY published_at ASC;
                """;
            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct))
            {
                var id = reader.GetString(0);
                var title = reader.GetString(1);
                var tags = reader.IsDBNull(2) ? "note" : reader.GetString(2);
                var body = reader.GetString(3);
                if (ContentSecurityGuard.DetectNoteWriteThreat(body) is not null
                    || ContentSecurityGuard.DetectNoteWriteThreat(title) is not null)
                {
                    continue;
                }

                var docHash = ComputeDocContentHash(title, body);
                var dedupKey = $"doc|{id}|upsert|1|{docHash}";
                if (alreadyEmittedKeys.Contains(dedupKey))
                {
                    continue;
                }

                toAppend.Add(new SyncOpRecord(
                    OpId: UlidGenerator.NewUlid(),
                    SchemaVersion: KnowledgeDb.CurrentSchemaVersion,
                    DeviceId: db.DeviceId,
                    Hlc: db.Clock.Next().Format(),
                    EntityType: "doc",
                    EntityId: id,
                    Action: "upsert",
                    SlotVersion: 1,
                    ParentHash: docHash,
                    SyncScope: "shared",
                    Title: title,
                    Tags: tags,
                    BodyMd: body,
                    TimestampUtc: reader.GetString(4),
                    ContentHash: docHash));
            }
        }

        if (!dryRun && toAppend.Count > 0)
        {
            var sb = new StringBuilder();
            foreach (var op in toAppend)
            {
                var json = JsonSerializer.Serialize(op, LineJsonOptions);
                sb.AppendLine(string.IsNullOrEmpty(passphrase) ? json : OpLogEncryption.EncryptLine(json, passphrase));
            }

            await File.AppendAllTextAsync(ownLogPath, sb.ToString(), new UTF8Encoding(false), ct);
        }

        return toAppend.Count;
    }

    private static async Task<ReplayOutcome> ReplayMemoryOpAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        SyncOpRecord op,
        bool dryRun,
        CancellationToken ct)
    {
        var nowIso = op.TimestampUtc ?? KnowledgeRepository.FormatUtc(DateTimeOffset.UtcNow);

        // Re-apply full security guard on incoming memory fact
        var sanitizedFact = ContentSecurityGuard.StripPrivateAndContextTags(op.Fact ?? string.Empty);
        if (string.Equals(op.Action, "upsert", StringComparison.OrdinalIgnoreCase))
        {
            if (string.IsNullOrWhiteSpace(sanitizedFact)
                || ContentSecurityGuard.IsOnlyRedactedPlaceholder(sanitizedFact)
                || ContentSecurityGuard.DetectMemoryThreat(sanitizedFact) is not null)
            {
                return ReplayOutcome.RejectedSecurity;
            }
        }

        // Check existing row state by entityId
        bool exists = false;
        int localVersion = 0;
        string? localHlc = null;
        string? localDevice = null;
        string? localParentHash = null;
        string? localFact = null;
        string? localDeletedAt = null;
        string? localValidTo = null;
        string? localSupersededBy = null;

        await using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = """
                SELECT slot_version, hlc, device_id, parent_hash, fact, deleted_at, valid_to, superseded_by
                FROM agent_memories
                WHERE id = $id
                LIMIT 1;
                """;
            sel.Parameters.AddWithValue("$id", op.EntityId);
            await using var r = await sel.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                exists = true;
                localVersion = r.GetInt32(0);
                localHlc = r.IsDBNull(1) ? null : r.GetString(1);
                localDevice = r.IsDBNull(2) ? null : r.GetString(2);
                localParentHash = r.IsDBNull(3) ? null : r.GetString(3);
                localFact = r.GetString(4);
                localDeletedAt = r.IsDBNull(5) ? null : r.GetString(5);
                localValidTo = r.IsDBNull(6) ? null : r.GetString(6);
                localSupersededBy = r.IsDBNull(7) ? null : r.GetString(7);
            }
        }

        if (string.Equals(op.Action, "tombstone", StringComparison.OrdinalIgnoreCase))
        {
            var targetId = op.EntityId;
            if (!exists)
            {
                // v2.9.1: Fallback to content-hash match when entityIds diverged across devices
                var tombstoneHash = !string.IsNullOrWhiteSpace(op.ContentHash)
                    ? op.ContentHash
                    : (!string.IsNullOrWhiteSpace(sanitizedFact) ? ComputeMemoryContentHash(sanitizedFact) : null);
                if (tombstoneHash is not null)
                {
                    var match = await FindExistingByContentHashAsync(conn, tx, tombstoneHash, op.Project, ct);
                    if (match is not null)
                    {
                        exists = true;
                        targetId = match.Id;
                        localVersion = match.SlotVersion;
                        localDeletedAt = null;
                    }
                }
            }

            if (!exists || localDeletedAt is not null)
            {
                return ReplayOutcome.SkippedStale;
            }

            if (!dryRun)
            {
                await using var upd = conn.CreateCommand();
                upd.Transaction = tx;
                upd.CommandText = """
                    UPDATE agent_memories
                    SET deleted_at = $del,
                        valid_to = $del,
                        superseded_by = COALESCE(superseded_by, $sup),
                        updated_at = $del,
                        hlc = $hlc,
                        slot_version = $ver
                    WHERE id = $id;
                    """;
                upd.Parameters.AddWithValue("$del", nowIso);
                upd.Parameters.AddWithValue("$sup", op.SupersededBy ?? "tombstone:sync");
                upd.Parameters.AddWithValue("$hlc", op.Hlc);
                upd.Parameters.AddWithValue("$ver", Math.Max(localVersion + 1, op.SlotVersion));
                upd.Parameters.AddWithValue("$id", targetId);
                await upd.ExecuteNonQueryAsync(ct);
            }

            return ReplayOutcome.Tombstoned;
        }

        var incomingIsSuperseded = IsSupersededHistory(op.ValidTo, op.SupersededBy);

        if (!exists)
        {
            // v2.8.1: Content-hash dedupe for divergent entityIds across devices (e.g., pre-Op-Log export/import).
            var incomingHash = !string.IsNullOrWhiteSpace(op.ContentHash)
                ? op.ContentHash
                : ComputeMemoryContentHash(sanitizedFact);

            var dupMatch = await FindExistingByContentHashAsync(conn, tx, incomingHash, op.Project, ct);
            if (dupMatch is not null)
            {
                // Superseded history op matching an existing memory must never overwrite or resurrect it.
                if (incomingIsSuperseded)
                {
                    return ReplayOutcome.Deduped;
                }

                if (!dryRun)
                {
                    await MergeDedupedMetadataAsync(conn, tx!, dupMatch, op, nowIso, ct);
                }

                return ReplayOutcome.Deduped;
            }

            if (!dryRun)
            {
                await using var ins = conn.CreateCommand();
                ins.Transaction = tx;
                ins.CommandText = """
                    INSERT INTO agent_memories (
                        id, project, category, created_at, updated_at, expires_at,
                        valid_from, valid_to, superseded_by, related_files,
                        slot_version, hlc, device_id, sync_scope, deleted_at, parent_hash, reuse_count, pinned, detail_doc_id, fact
                    )
                    VALUES (
                        $id, $proj, $cat, $now, $now, $exp,
                        $vf, $vt, $sup, $files,
                        $ver, $hlc, $dev, 'shared', NULL, $ph, $reuse, $pin, $detail, $fact
                    );
                    """;
                ins.Parameters.AddWithValue("$id", op.EntityId);
                ins.Parameters.AddWithValue("$proj", MemoryRepository.NormalizeProject(op.Project));
                ins.Parameters.AddWithValue("$cat", MemoryRepository.NormalizeAndValidateCategory(op.Category ?? "decision"));
                ins.Parameters.AddWithValue("$now", nowIso);
                ins.Parameters.AddWithValue("$exp", (object?)op.ExpiresAt ?? DBNull.Value);
                ins.Parameters.AddWithValue("$vf", (object?)(op.ValidFrom ?? nowIso) ?? DBNull.Value);
                ins.Parameters.AddWithValue("$vt", incomingIsSuperseded ? (object)(op.ValidTo ?? nowIso) : ((object?)op.ValidTo ?? DBNull.Value));
                ins.Parameters.AddWithValue("$sup", incomingIsSuperseded ? (object)(op.SupersededBy ?? "history:sync") : DBNull.Value);
                ins.Parameters.AddWithValue("$files", (object?)op.RelatedFiles ?? DBNull.Value);
                ins.Parameters.AddWithValue("$ver", Math.Max(1, op.SlotVersion));
                ins.Parameters.AddWithValue("$hlc", op.Hlc);
                ins.Parameters.AddWithValue("$dev", op.DeviceId);
                ins.Parameters.AddWithValue("$ph", (object?)op.ParentHash ?? DBNull.Value);
                ins.Parameters.AddWithValue("$reuse", op.ReuseCount);
                ins.Parameters.AddWithValue("$pin", op.Pinned ? 1 : 0);
                ins.Parameters.AddWithValue("$detail", (object?)op.DetailDocId ?? DBNull.Value);
                ins.Parameters.AddWithValue("$fact", sanitizedFact);
                await ins.ExecuteNonQueryAsync(ct);
            }

            return ReplayOutcome.Added;
        }

        // v2.8.1: Never allow a superseded history op to overwrite an active memory or resurrect as active.
        if (incomingIsSuperseded)
        {
            return ReplayOutcome.SkippedStale;
        }

        // CAS + HLC + parent_hash conflict detection
        var hlcCmp = HlcTimestamp.CompareStrings(op.Hlc, localHlc);
        if (op.SlotVersion < localVersion || (op.SlotVersion == localVersion && hlcCmp < 0))
        {
            return ReplayOutcome.SkippedStale;
        }

        // Concurrent divergent branch at same slot_version from another device -> quarantine conflict!
        var isDivergentBranch = op.SlotVersion == localVersion
            && !string.Equals(op.DeviceId, localDevice, StringComparison.Ordinal)
            && !string.Equals(sanitizedFact, localFact, StringComparison.Ordinal)
            && (op.ParentHash is null || string.Equals(op.ParentHash, localParentHash, StringComparison.Ordinal));

        if (isDivergentBranch)
        {
            if (!dryRun)
            {
                await RecordConflictAsync(conn, tx!, op, localHlc, localVersion, "concurrent_slot_branch", nowIso, ct);
            }

            return ReplayOutcome.Conflict;
        }

        if (string.Equals(sanitizedFact, localFact, StringComparison.Ordinal) && op.SlotVersion == localVersion)
        {
            return ReplayOutcome.SkippedStale;
        }

        if (!dryRun)
        {
            await using var upd = conn.CreateCommand();
            upd.Transaction = tx;
            upd.CommandText = """
                UPDATE agent_memories
                SET fact = $fact,
                    updated_at = $now,
                    expires_at = $exp,
                    related_files = $files,
                    slot_version = $ver,
                    hlc = $hlc,
                    device_id = $dev,
                    parent_hash = $ph,
                    detail_doc_id = $detail
                WHERE id = $id;
                """;
            upd.Parameters.AddWithValue("$fact", sanitizedFact);
            upd.Parameters.AddWithValue("$now", nowIso);
            upd.Parameters.AddWithValue("$exp", (object?)op.ExpiresAt ?? DBNull.Value);
            upd.Parameters.AddWithValue("$files", (object?)op.RelatedFiles ?? DBNull.Value);
            upd.Parameters.AddWithValue("$ver", Math.Max(localVersion + 1, op.SlotVersion));
            upd.Parameters.AddWithValue("$hlc", op.Hlc);
            upd.Parameters.AddWithValue("$dev", op.DeviceId);
            upd.Parameters.AddWithValue("$ph", (object?)op.ParentHash ?? DBNull.Value);
            upd.Parameters.AddWithValue("$detail", (object?)op.DetailDocId ?? DBNull.Value);
            upd.Parameters.AddWithValue("$id", op.EntityId);
            await upd.ExecuteNonQueryAsync(ct);
        }

        return ReplayOutcome.Updated;
    }

    private sealed record ExistingMemoryMatch(
        string Id,
        string Project,
        string Category,
        string? RelatedFiles,
        string? ExpiresAt,
        string? DetailDocId,
        string? Hlc,
        int SlotVersion,
        bool Pinned,
        int ReuseCount,
        bool IsActive);

    private static async Task<ExistingMemoryMatch?> FindExistingByContentHashAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        string targetHash,
        string? incomingProject,
        CancellationToken ct)
    {
        var normalizedIncomingProj = MemoryRepository.NormalizeProject(incomingProject);
        ExistingMemoryMatch? best = null;

        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            SELECT id, project, category, fact, related_files, expires_at, detail_doc_id,
                   hlc, slot_version, pinned, reuse_count, valid_to, superseded_by
            FROM agent_memories
            WHERE deleted_at IS NULL;
            """;

        await using var r = await cmd.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct))
        {
            var fact = r.GetString(3);
            if (!string.Equals(ComputeMemoryContentHash(fact), targetHash, StringComparison.Ordinal))
            {
                continue;
            }

            var validTo = r.IsDBNull(11) ? null : r.GetString(11);
            var supersededBy = r.IsDBNull(12) ? null : r.GetString(12);
            var isActive = !IsSupersededHistory(validTo, supersededBy);
            var candidate = new ExistingMemoryMatch(
                Id: r.GetString(0),
                Project: r.GetString(1),
                Category: r.GetString(2),
                RelatedFiles: r.IsDBNull(4) ? null : r.GetString(4),
                ExpiresAt: r.IsDBNull(5) ? null : r.GetString(5),
                DetailDocId: r.IsDBNull(6) ? null : r.GetString(6),
                Hlc: r.IsDBNull(7) ? null : r.GetString(7),
                SlotVersion: r.GetInt32(8),
                Pinned: r.GetInt32(9) != 0,
                ReuseCount: r.GetInt32(10),
                IsActive: isActive);

            if (best is null)
            {
                best = candidate;
                continue;
            }

            // Prefer active over history, then same project over different project.
            var candSameProj = string.Equals(candidate.Project, normalizedIncomingProj, StringComparison.OrdinalIgnoreCase);
            var bestSameProj = string.Equals(best.Project, normalizedIncomingProj, StringComparison.OrdinalIgnoreCase);
            if ((candidate.IsActive && !best.IsActive)
                || (candidate.IsActive == best.IsActive && candSameProj && !bestSameProj))
            {
                best = candidate;
            }
        }

        return best;
    }

    /// <summary>
    /// Deterministic metadata merge when remapping a duplicate content-hash op onto an existing entityId:
    /// - Monotonic fields: pinned = local || remote, reuse_count = max(local, remote), slot_version = max(local, remote).
    /// - HLC-newer wins for category, project (if non-empty), expires_at, related_files (if non-empty), detail_doc_id (if non-empty).
    /// - If HLC-older, fills only missing local related_files / detail_doc_id without overwriting populated local metadata.
    /// </summary>
    private static async Task MergeDedupedMetadataAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        ExistingMemoryMatch local,
        SyncOpRecord remote,
        string nowIso,
        CancellationToken ct)
    {
        var remoteNewer = HlcTimestamp.CompareStrings(remote.Hlc, local.Hlc) > 0;
        var mergedPinned = local.Pinned || remote.Pinned;
        var mergedReuse = Math.Max(local.ReuseCount, remote.ReuseCount);
        var mergedVersion = Math.Max(local.SlotVersion, remote.SlotVersion);
        var mergedHlc = remoteNewer ? remote.Hlc : (local.Hlc ?? remote.Hlc);

        var mergedProject = remoteNewer && !string.IsNullOrWhiteSpace(remote.Project)
            ? MemoryRepository.NormalizeProject(remote.Project)
            : local.Project;
        var mergedCategory = remoteNewer && !string.IsNullOrWhiteSpace(remote.Category)
            ? MemoryRepository.NormalizeAndValidateCategory(remote.Category)
            : local.Category;
        var mergedFiles = remoteNewer
            ? (!string.IsNullOrWhiteSpace(remote.RelatedFiles) ? remote.RelatedFiles : local.RelatedFiles)
            : (!string.IsNullOrWhiteSpace(local.RelatedFiles) ? local.RelatedFiles : remote.RelatedFiles);
        var mergedExpires = remoteNewer ? (remote.ExpiresAt ?? local.ExpiresAt) : (local.ExpiresAt ?? remote.ExpiresAt);
        var mergedDetail = remoteNewer
            ? (!string.IsNullOrWhiteSpace(remote.DetailDocId) ? remote.DetailDocId : local.DetailDocId)
            : (!string.IsNullOrWhiteSpace(local.DetailDocId) ? local.DetailDocId : remote.DetailDocId);

        await using var upd = conn.CreateCommand();
        upd.Transaction = tx;
        upd.CommandText = """
            UPDATE agent_memories
            SET project = $proj,
                category = $cat,
                related_files = $files,
                expires_at = $exp,
                detail_doc_id = $detail,
                pinned = $pin,
                reuse_count = $reuse,
                slot_version = $ver,
                hlc = $hlc,
                updated_at = CASE WHEN $newer = 1 THEN $now ELSE updated_at END
            WHERE id = $id;
            """;
        upd.Parameters.AddWithValue("$proj", mergedProject);
        upd.Parameters.AddWithValue("$cat", mergedCategory);
        upd.Parameters.AddWithValue("$files", (object?)mergedFiles ?? DBNull.Value);
        upd.Parameters.AddWithValue("$exp", (object?)mergedExpires ?? DBNull.Value);
        upd.Parameters.AddWithValue("$detail", (object?)mergedDetail ?? DBNull.Value);
        upd.Parameters.AddWithValue("$pin", mergedPinned ? 1 : 0);
        upd.Parameters.AddWithValue("$reuse", mergedReuse);
        upd.Parameters.AddWithValue("$ver", mergedVersion);
        upd.Parameters.AddWithValue("$hlc", mergedHlc);
        upd.Parameters.AddWithValue("$newer", remoteNewer ? 1 : 0);
        upd.Parameters.AddWithValue("$now", nowIso);
        upd.Parameters.AddWithValue("$id", local.Id);
        await upd.ExecuteNonQueryAsync(ct);
    }

    private static async Task<ReplayOutcome> ReplayDocOpAsync(
        SqliteConnection conn,
        SqliteTransaction? tx,
        SyncOpRecord op,
        bool dryRun,
        CancellationToken ct)
    {
        var body = ContentSecurityGuard.StripPrivateAndContextTags(op.BodyMd ?? string.Empty);
        var title = ContentSecurityGuard.StripPrivateAndContextTags(op.Title ?? op.EntityId);
        if (ContentSecurityGuard.DetectNoteWriteThreat(body) is not null
            || ContentSecurityGuard.DetectNoteWriteThreat(title) is not null)
        {
            return ReplayOutcome.RejectedSecurity;
        }

        bool exists;
        await using (var sel = conn.CreateCommand())
        {
            sel.Transaction = tx;
            sel.CommandText = "SELECT 1 FROM knowledge_docs WHERE id = $id LIMIT 1;";
            sel.Parameters.AddWithValue("$id", op.EntityId);
            exists = await sel.ExecuteScalarAsync(ct) is not null;
        }

        if (!exists)
        {
            // v2.9.0: Content-hash dedupe for notes whose IDs diverged across devices
            var incomingHash = !string.IsNullOrWhiteSpace(op.ContentHash)
                ? op.ContentHash
                : ComputeDocContentHash(title, body);

            await using var dupCmd = conn.CreateCommand();
            dupCmd.Transaction = tx;
            dupCmd.CommandText = "SELECT title, body_md FROM knowledge_docs WHERE kind = 'note';";
            await using var r = await dupCmd.ExecuteReaderAsync(ct);
            while (await r.ReadAsync(ct))
            {
                if (string.Equals(ComputeDocContentHash(r.GetString(0), r.GetString(1)), incomingHash, StringComparison.Ordinal))
                {
                    return ReplayOutcome.Deduped;
                }
            }
        }

        if (!dryRun)
        {
            var nowIso = op.TimestampUtc ?? KnowledgeRepository.FormatUtc(DateTimeOffset.UtcNow);
            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                INSERT INTO knowledge_docs (
                    id, kind, title, source_url, published_at, collected_at,
                    one_line_summary, tags, est_tokens, headings_preview, body_md
                )
                VALUES (
                    $id, 'note', $title, NULL, $now, $now,
                    $sum, $tags, $tok, $head, $body
                )
                ON CONFLICT(id) DO UPDATE SET
                    title = excluded.title,
                    published_at = excluded.published_at,
                    one_line_summary = excluded.one_line_summary,
                    tags = excluded.tags,
                    est_tokens = excluded.est_tokens,
                    headings_preview = excluded.headings_preview,
                    body_md = excluded.body_md;
                """;
            cmd.Parameters.AddWithValue("$id", op.EntityId);
            cmd.Parameters.AddWithValue("$title", title);
            cmd.Parameters.AddWithValue("$now", nowIso);
            cmd.Parameters.AddWithValue("$sum", TextFormatting.ExtractSummaryFromMarkdown(body, title));
            cmd.Parameters.AddWithValue("$tags", op.Tags ?? "note,sync");
            cmd.Parameters.AddWithValue("$tok", TextFormatting.EstimateTokens(body));
            cmd.Parameters.AddWithValue("$head", (object?)TextFormatting.BuildHeadingsPreview(body) ?? DBNull.Value);
            cmd.Parameters.AddWithValue("$body", body);
            await cmd.ExecuteNonQueryAsync(ct);
        }

        return exists ? ReplayOutcome.Updated : ReplayOutcome.Added;
    }

    private static async Task<bool> IsOpAppliedAsync(SqliteConnection conn, SqliteTransaction? tx, string opId, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM sync_applied_ops WHERE op_id = $id LIMIT 1;";
        cmd.Parameters.AddWithValue("$id", opId);
        return await cmd.ExecuteScalarAsync(ct) is not null;
    }

    private static async Task MarkOpAppliedAsync(SqliteConnection conn, SqliteTransaction tx, SyncOpRecord op, CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT OR IGNORE INTO sync_applied_ops (op_id, device_id, hlc, applied_at)
            VALUES ($id, $dev, $hlc, $now);
            """;
        cmd.Parameters.AddWithValue("$id", op.OpId);
        cmd.Parameters.AddWithValue("$dev", op.DeviceId);
        cmd.Parameters.AddWithValue("$hlc", op.Hlc);
        cmd.Parameters.AddWithValue("$now", KnowledgeRepository.FormatUtc(DateTimeOffset.UtcNow));
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static async Task RecordConflictAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        SyncOpRecord op,
        string? localHlc,
        int localVersion,
        string reason,
        string nowIso,
        CancellationToken ct)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            INSERT INTO sync_conflicts (
                conflict_id, entity_id, local_hlc, remote_hlc,
                local_version, remote_version, remote_payload, reason, created_at
            )
            VALUES (
                $cid, $eid, $lhlc, $rhlc,
                $lver, $rver, $payload, $reason, $now
            );
            """;
        cmd.Parameters.AddWithValue("$cid", UlidGenerator.NewUlid());
        cmd.Parameters.AddWithValue("$eid", op.EntityId);
        cmd.Parameters.AddWithValue("$lhlc", (object?)localHlc ?? DBNull.Value);
        cmd.Parameters.AddWithValue("$rhlc", op.Hlc);
        cmd.Parameters.AddWithValue("$lver", localVersion);
        cmd.Parameters.AddWithValue("$rver", op.SlotVersion);
        cmd.Parameters.AddWithValue("$payload", JsonSerializer.Serialize(op, LineJsonOptions));
        cmd.Parameters.AddWithValue("$reason", reason);
        cmd.Parameters.AddWithValue("$now", nowIso);
        await cmd.ExecuteNonQueryAsync(ct);
    }
}
