using KnowledgeMcp.Mcp;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Tests;

public sealed class BitemporalAndDecayTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public BitemporalAndDecayTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-bitemp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "knowledge.sqlite");
    }

    public void Dispose()
    {
        if (!Directory.Exists(_tempDir))
        {
            return;
        }

        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Ignore transient cleanup race on Windows.
        }
    }

    [Fact]
    public async Task SupersedeAndSlotOverwrite_ArchiveHistory_KeepActiveClean_AndSupportIncludeHistory()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var repo = new MemoryRepository(db);
        var tools = new MemoryTools(repo);

        // 1. Explicit supersede archives old memory instead of deleting it
        var first = await repo.RememberAsync(
            "Use MySQL 8.0 for primary store.",
            "decision",
            "app",
            nowOverride: DateTimeOffset.UtcNow.AddDays(-10));

        var second = await repo.RememberAsync(
            "Use SQLite WAL for primary store.",
            "decision",
            "app",
            supersedeId: first.Memory.Id,
            nowOverride: DateTimeOffset.UtcNow.AddDays(-1));

        Assert.Equal(first.Memory.Id, second.SupersededId);

        // Active recall returns only latest
        var activeOnly = await tools.Recall("primary store", project: "app");
        var activeItem = Assert.Single(activeOnly);
        Assert.Equal(second.Memory.Id, activeItem.Id);
        Assert.Null(activeItem.ValidTo);

        // History recall returns both active and archived with validTo + supersededBy
        var withHistory = await tools.Recall("primary store", project: "app", include_history: true);
        Assert.Equal(2, withHistory.Count);
        var archived = Assert.Single(withHistory, m => m.Id == first.Memory.Id);
        Assert.NotNull(archived.ValidTo);
        Assert.Equal(second.Memory.Id, archived.SupersededBy);

        // Re-inserting an archived fact creates a fresh active row instead of merging into archived history
        var resurrected = await repo.RememberAsync("Use MySQL 8.0 for primary store.", "decision", "app");
        Assert.Equal("created", resurrected.Status);
        Assert.NotEqual(first.Memory.Id, resurrected.Memory.Id);

        // 2. Non-checkpoint slot overwrite archives prior version under {slotId}@{timestamp}
        await repo.RememberAsync(
            "API uses REST v1 pagination.",
            "decision",
            "app",
            slot: "api-style",
            nowOverride: DateTimeOffset.UtcNow.AddHours(-2));

        var slotUpdated = await repo.RememberAsync(
            "API uses cursor v2 pagination.",
            "decision",
            "app",
            slot: "api-style",
            nowOverride: DateTimeOffset.UtcNow.AddHours(-1));

        Assert.Equal("updated_slot", slotUpdated.Status);
        var activeSlot = await tools.Recall("pagination", project: "app");
        Assert.Single(activeSlot);
        Assert.Contains("cursor v2", activeSlot[0].Fact);

        var historySlot = await tools.Recall("pagination", project: "app", include_history: true);
        Assert.Equal(2, historySlot.Count);
        var archivedSlot = Assert.Single(historySlot, m => m.ValidTo is not null);
        Assert.StartsWith("mem:app:decision:api-style@", archivedSlot.Id);
        Assert.Equal("mem:app:decision:api-style", archivedSlot.SupersededBy);

        // 3. Checkpoint slot overwrites in-place WITHOUT leaving archived history
        await repo.RememberAsync("Checkpoint step 1", "checkpoint", "app", slot: "active-goal");
        await repo.RememberAsync("Checkpoint step 2", "checkpoint", "app", slot: "active-goal");
        var cpHistory = await tools.Recall("Checkpoint", project: "app", include_history: true);
        Assert.Single(cpHistory);
        Assert.Contains("step 2", cpHistory[0].Fact);

        // 4. Passing same slotId as both slot and supersede_id archives cleanly without UNIQUE collision
        var sameSlotSuperseded = await repo.RememberAsync(
            "API uses cursor v3 pagination.",
            "decision",
            "app",
            supersedeId: "mem:app:decision:api-style",
            slot: "api-style");
        Assert.Equal("updated_slot", sameSlotSuperseded.Status);
        Assert.Equal("mem:app:decision:api-style", sameSlotSuperseded.SupersededId);
    }

    [Fact]
    public async Task RecencyDecay_BoostsNewerHandoffs_WhilePreferencesDoNotDecay()
    {
        var now = DateTimeOffset.UtcNow;

        // Direct math check: preference has zero decay regardless of age
        var prefFresh = MemoryRepository.ComputeRecencyBoost("preference", KnowledgeRepository.FormatUtc(now), now);
        var prefYearOld = MemoryRepository.ComputeRecencyBoost("preference", KnowledgeRepository.FormatUtc(now.AddDays(-365)), now);
        Assert.Equal(prefFresh, prefYearOld, precision: 6);

        // Handoff decays much faster (tau=7d) than decision (tau=180d)
        var handoffOld = MemoryRepository.ComputeRecencyBoost("handoff", KnowledgeRepository.FormatUtc(now.AddDays(-30)), now);
        var handoffNew = MemoryRepository.ComputeRecencyBoost("handoff", KnowledgeRepository.FormatUtc(now), now);
        var decisionOld = MemoryRepository.ComputeRecencyBoost("decision", KnowledgeRepository.FormatUtc(now.AddDays(-30)), now);
        Assert.True(handoffNew > handoffOld);
        Assert.True(decisionOld > handoffOld);

        // End-to-end RRF tie-break with identical vectors: newer handoff ranks ahead of older handoff
        using var db = KnowledgeDb.Initialize(_dbPath);
        var repo = new MemoryRepository(db);
        var sharedVec = MakeUnitVector(42);

        await repo.RememberAsync(
            "Old deploy checklist item alpha.",
            "handoff",
            "app",
            embedding: sharedVec,
            ttlDays: 60,
            nowOverride: now.AddDays(-20),
            slot: "old-item");

        await repo.RememberAsync(
            "New deploy checklist item beta.",
            "handoff",
            "app",
            embedding: sharedVec,
            ttlDays: 60,
            nowOverride: now,
            slot: "new-item");

        var results = await repo.RecallAsync("deploy checklist", sharedVec, project: "app", limit: 5);
        Assert.Equal(2, results.Count);
        Assert.Contains("New deploy checklist", results[0].Fact);
    }

    private static float[] MakeUnitVector(int seed)
    {
        var rng = new Random(seed);
        var v = new float[KnowledgeDb.EmbeddingDimensions];
        var sumSq = 0f;
        for (var i = 0; i < v.Length; i++)
        {
            v[i] = (float)(rng.NextDouble() * 2.0 - 1.0);
            sumSq += v[i] * v[i];
        }

        var norm = MathF.Sqrt(sumSq);
        for (var i = 0; i < v.Length; i++)
        {
            v[i] /= norm;
        }

        return v;
    }
}
