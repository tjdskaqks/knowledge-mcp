using KnowledgeMcp.Indexing;
using KnowledgeMcp.Ingestion;
using KnowledgeMcp.Maintenance;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Storage;
using KnowledgeMcp.Sync;

namespace KnowledgeMcp.Tests;

public sealed class V29FeaturesTests : IDisposable
{
    private readonly string _tempDir;

    public V29FeaturesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"kmcp-v29-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Ignore Windows file-lock cleanup race
        }
    }

    [Fact]
    public async Task Consolidate_DryRunIsLossless_AndRealRunArchivesExpiredTtl()
    {
        var dbPath = Path.Combine(_tempDir, "consolidate.sqlite");
        using var db = KnowledgeDb.Initialize(dbPath);
        var mem = new MemoryRepository(db);

        var active = await mem.RememberAsync("Active architectural decision.", "decision", "proj-c");
        var expiring = await mem.RememberAsync("Short-lived TTL note.", "handoff", "proj-c", ttlDays: 1);

        // Force expires_at into the past to test deterministic TTL archival
        await using (var conn = db.OpenConnection(loadVec: false))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE agent_memories SET expires_at = '2020-01-01T00:00:00Z' WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", expiring.Memory.Id);
            await cmd.ExecuteNonQueryAsync();
        }

        // Dry-run reports 1 expired memory without mutating DB
        var dry = await ConsolidationService.RunAsync(db, dryRun: true);
        Assert.True(dry.DryRun);
        Assert.Null(dry.SnapshotPath);
        Assert.Equal(1, dry.ExpiredArchived);

        // Real run creates online snapshot and archives expired memory via superseded_by = 'expired:ttl'
        var real = await ConsolidationService.RunAsync(db, dryRun: false);
        Assert.False(real.DryRun);
        Assert.NotNull(real.SnapshotPath);
        Assert.True(File.Exists(real.SnapshotPath!));
        Assert.Equal(1, real.ExpiredArchived);
        Assert.Equal(1, await mem.MemoryCountAsync());

        // Verify original row is preserved as history (not hard-deleted)
        await using (var conn = db.OpenConnection(loadVec: false))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT superseded_by FROM agent_memories WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", expiring.Memory.Id);
            Assert.Equal("expired:ttl", Convert.ToString(await cmd.ExecuteScalarAsync()));
        }

        Assert.NotNull(active);
    }

    [Fact]
    public async Task RecallAsOf_ReturnsMemoriesValidAtExactPointInTime()
    {
        var dbPath = Path.Combine(_tempDir, "asof.sqlite");
        using var db = KnowledgeDb.Initialize(dbPath);
        var mem = new MemoryRepository(db);

        var v1 = await mem.RememberAsync("Old policy: use REST v1.", "decision", "proj-t");
        var v2 = await mem.RememberAsync("New policy: use REST v2.", "decision", "proj-t", supersedeId: v1.Memory.Id);

        // Set explicit bitemporal windows so boundaries are deterministic
        await using (var conn = db.OpenConnection(loadVec: false))
        {
            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE agent_memories SET valid_from = '2026-01-01T00:00:00Z', valid_to = '2026-06-01T00:00:00Z' WHERE id = $id;";
                cmd.Parameters.AddWithValue("$id", v1.Memory.Id);
                await cmd.ExecuteNonQueryAsync();
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = "UPDATE agent_memories SET valid_from = '2026-06-01T00:00:00Z', valid_to = $max WHERE id = $id;";
                cmd.Parameters.AddWithValue("$max", KnowledgeDb.MaxValidityTs);
                cmd.Parameters.AddWithValue("$id", v2.Memory.Id);
                await cmd.ExecuteNonQueryAsync();
            }
        }

        // Before 2026-01-01 -> nothing
        var before = await mem.RecallAsOfAsync("2025-12-31T23:59:59Z", project: "proj-t");
        Assert.Empty(before);

        // At 2026-03-15 -> only v1
        var duringV1 = await mem.RecallAsOfAsync("2026-03-15T12:00:00Z", project: "proj-t");
        Assert.Single(duringV1);
        Assert.Equal(v1.Memory.Id, duringV1[0].Id);

        // At 2026-09-01 -> only v2
        var duringV2 = await mem.RecallAsOfAsync("2026-09-01T00:00:00Z", project: "proj-t");
        Assert.Single(duringV2);
        Assert.Equal(v2.Memory.Id, duringV2[0].Id);
    }

    [Fact]
    public async Task OpLogEncryption_AeadRoundTrip_AndWrongPassphraseRejected()
    {
        var syncDir = Path.Combine(_tempDir, "sync-enc");
        using var dbA = KnowledgeDb.Initialize(Path.Combine(_tempDir, "enc-a.sqlite"));
        using var dbB = KnowledgeDb.Initialize(Path.Combine(_tempDir, "enc-b.sqlite"));
        var memA = new MemoryRepository(dbA);
        var memB = new MemoryRepository(dbB);

        await memA.RememberAsync("Encrypted sync fact across devices.", "decision", "proj-e");

        var exportA = await OpLogSyncService.SyncAsync(dbA, syncDir, dryRun: false, passphrase: "correct-horse-battery");
        Assert.Equal(1, exportA.ExportedOps);

        // Verify file on disk is encrypted (ENC1: envelope, plaintext not visible)
        var logFile = Assert.Single(Directory.GetFiles(syncDir, "oplog-*.jsonl"));
        var raw = await File.ReadAllTextAsync(logFile);
        Assert.StartsWith(OpLogEncryption.EnvelopePrefix, raw.Trim());
        Assert.DoesNotContain("Encrypted sync fact", raw);

        // Wrong passphrase -> rejectedSecurity=1, added=0
        var badSync = await OpLogSyncService.SyncAsync(dbB, syncDir, dryRun: false, passphrase: "wrong-passphrase");
        Assert.Equal(0, badSync.Added);
        Assert.Equal(1, badSync.RejectedSecurity);

        // Correct passphrase -> added=1
        var goodSync = await OpLogSyncService.SyncAsync(dbB, syncDir, dryRun: false, passphrase: "correct-horse-battery");
        Assert.Equal(1, goodSync.Added);
        Assert.Equal(1, await memB.MemoryCountAsync());
    }

    [Fact]
    public async Task OpLogSync_UnifiedNoteSync_DeduplicatesDivergentNoteIds()
    {
        var syncDir = Path.Combine(_tempDir, "sync-notes");
        using var dbA = KnowledgeDb.Initialize(Path.Combine(_tempDir, "note-a.sqlite"));
        using var dbB = KnowledgeDb.Initialize(Path.Combine(_tempDir, "note-b.sqlite"));
        var repoA = new KnowledgeRepository(dbA);
        var repoB = new KnowledgeRepository(dbB);

        // Both devices have the exact same note content under different IDs
        var now = DateTimeOffset.UtcNow;
        await repoA.UpsertAsync(new KnowledgeDocument("note:adr-alpha", "note", "ADR 001", null, now, "Summary", "# ADR 001\nUse SQLite WAL.", "note,adr", now));
        await repoB.UpsertAsync(new KnowledgeDocument("note:adr-beta", "note", "ADR 001", null, now, "Summary", "# ADR 001\nUse SQLite WAL.", "note,adr", now));

        // Export from A
        var syncA = await OpLogSyncService.SyncAsync(dbA, syncDir, dryRun: false);
        Assert.Equal(1, syncA.ExportedOps);

        // B syncs -> dedupes the identical note instead of duplicating!
        var syncB = await OpLogSyncService.SyncAsync(dbB, syncDir, dryRun: false);
        Assert.Equal(1, syncB.Deduped);
        Assert.Equal(0, syncB.Added);
        Assert.Equal(1, await repoB.CountAsync());
    }

    [Fact]
    public async Task DoctorSync_DetectsDriftAndReportsInSyncAfterMerge()
    {
        var syncDir = Path.Combine(_tempDir, "sync-drift");
        using var dbA = KnowledgeDb.Initialize(Path.Combine(_tempDir, "drift-a.sqlite"));
        using var dbB = KnowledgeDb.Initialize(Path.Combine(_tempDir, "drift-b.sqlite"));
        var memA = new MemoryRepository(dbA);

        await memA.RememberAsync("Shared drift test fact.", "decision", "proj-d");
        await OpLogSyncService.SyncAsync(dbA, syncDir, dryRun: false);

        // Before B syncs -> drift detected
        var driftBefore = await OpLogSyncService.CheckSyncDriftAsync(dbB, syncDir);
        Assert.False(driftBefore.InSync);
        Assert.Equal(1, driftBefore.DryRunReport.Added);

        // After B syncs -> IN_SYNC
        await OpLogSyncService.SyncAsync(dbB, syncDir, dryRun: false);
        var driftAfter = await OpLogSyncService.CheckSyncDriftAsync(dbB, syncDir);
        Assert.True(driftAfter.InSync);
        Assert.Equal(0, driftAfter.DryRunReport.Added);
    }

    [Fact]
    public async Task ReadOnlyMirror_RefusesReverseImport()
    {
        var mirrorDir = Path.Combine(_tempDir, "ro-mirror");
        Directory.CreateDirectory(mirrorDir);
        await File.WriteAllTextAsync(Path.Combine(mirrorDir, DocumentImporter.ReadOnlyMirrorSentinelFile), "# READ-ONLY MIRROR\n");
        await File.WriteAllTextAsync(Path.Combine(mirrorDir, "note.md"), "# Test\nBody");

        Assert.True(DocumentImporter.IsReadOnlyMirrorDirectory(mirrorDir));
        await Assert.ThrowsAsync<InvalidOperationException>(() => DocumentImporter.ImportPathAsync(mirrorDir));
    }

    [Fact]
    public async Task EntityIndex_DerivedRebuildable_AndDefaultBoostOff()
    {
        var dbPath = Path.Combine(_tempDir, "entity.sqlite");
        using var db = KnowledgeDb.Initialize(dbPath);
        var mem = new MemoryRepository(db);

        await mem.RememberAsync("Updated `OpLogSyncService` in Program.cs for HLC.", "decision", "proj-ent");
        var count = await EntityIndexService.RebuildAsync(db);
        Assert.True(count >= 2);
        Assert.False(EntityIndexService.IsEntityBoostEnabled());
    }

    [Fact]
    public async Task ExpiredMemory_TombstonePropagatesAcrossDivergentIds_AndConvergesIdempotently()
    {
        var syncDir = Path.Combine(_tempDir, "sync-expiry");
        using var dbPc = KnowledgeDb.Initialize(Path.Combine(_tempDir, "pc-exp.sqlite"));
        using var dbVm = KnowledgeDb.Initialize(Path.Combine(_tempDir, "vm-exp.sqlite"));
        var memPc = new MemoryRepository(dbPc);
        var memVm = new MemoryRepository(dbVm);

        // Both devices hold the same expiring checkpoint under divergent entityIds + 1 permanent decision
        var expFact = "Checkpoint P5: expires on 2020-01-01.";
        var permFact = "Permanent architecture decision.";
        var pcExp = await memPc.RememberAsync(expFact, "checkpoint", "proj-exp", ttlDays: 1);
        var vmExp = await memVm.RememberAsync(expFact, "checkpoint", "proj-exp", ttlDays: 1);
        await memPc.RememberAsync(permFact, "decision", "proj-exp");
        await memVm.RememberAsync(permFact, "decision", "proj-exp");
        Assert.NotEqual(pcExp.Memory.Id, vmExp.Memory.Id);

        // Force expires_at into the past on PC only (simulating PC expiry trigger)
        await using (var conn = dbPc.OpenConnection(loadVec: false))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "UPDATE agent_memories SET expires_at = '2020-01-01T00:00:00Z' WHERE id = $id;";
            cmd.Parameters.AddWithValue("$id", pcExp.Memory.Id);
            await cmd.ExecuteNonQueryAsync();
        }

        // PC consolidates -> soft-tombstones expired memory (does not hard-delete)
        var cons = await ConsolidationService.RunAsync(dbPc, dryRun: false);
        Assert.Equal(1, cons.ExpiredArchived);
        Assert.Equal(1, await memPc.MemoryCountAsync());

        // PC exports tombstone op
        var pcSync = await OpLogSyncService.SyncAsync(dbPc, syncDir, dryRun: false);
        Assert.True(pcSync.ExportedOps >= 2);

        // VM replays PC's oplog -> matches divergent entityId by content_hash and tombstones it!
        var vmSync1 = await OpLogSyncService.SyncAsync(dbVm, syncDir, dryRun: false);
        Assert.Equal(1, vmSync1.Tombstoned);
        Assert.Equal(1, await memVm.MemoryCountAsync());

        // Second sync on VM is strictly idempotent (added=0, tombstoned=0)
        var vmSync2 = await OpLogSyncService.SyncAsync(dbVm, syncDir, dryRun: false);
        Assert.Equal(0, vmSync2.Added);
        Assert.Equal(0, vmSync2.Tombstoned);

        // Both devices converge to identical active count and identical localStateHash!
        Assert.Equal(await memPc.MemoryCountAsync(), await memVm.MemoryCountAsync());
        Assert.Equal(
            await OpLogSyncService.ComputeLocalStateHashAsync(dbPc),
            await OpLogSyncService.ComputeLocalStateHashAsync(dbVm));
    }
}
