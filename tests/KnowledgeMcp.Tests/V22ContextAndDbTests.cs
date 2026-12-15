using KnowledgeMcp.Mcp;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Storage;
using ModelContextProtocol.Protocol;

namespace KnowledgeMcp.Tests;

public sealed class V22ContextAndDbTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public V22ContextAndDbTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-v22-{Guid.NewGuid():N}");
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
    public void KnowledgeDb_ThrowsOnOrphanWalOrShmSidecarWithoutMainDb()
    {
        var orphanWalDb = Path.Combine(_tempDir, "orphan-wal.sqlite");
        File.WriteAllText(orphanWalDb + "-wal", "stale wal bytes");
        var walEx = Assert.Throws<InvalidOperationException>(() => KnowledgeDb.Initialize(orphanWalDb));
        Assert.Contains("Orphan SQLite WAL/SHM", walEx.Message);

        var orphanShmDb = Path.Combine(_tempDir, "orphan-shm.sqlite");
        File.WriteAllText(orphanShmDb + "-shm", "stale shm bytes");
        var shmEx = Assert.Throws<InvalidOperationException>(() => KnowledgeDb.Initialize(orphanShmDb));
        Assert.Contains("Orphan SQLite WAL/SHM", shmEx.Message);
    }

    [Fact]
    public async Task KnowledgeDb_ConcurrentColdStartAcrossFourTasks_SucceedsCleanly()
    {
        var concurrentDbPath = Path.Combine(_tempDir, "concurrent-cold.sqlite");
        var tasks = Enumerable.Range(0, 4).Select(_ => Task.Run(() =>
        {
            using var db = KnowledgeDb.Initialize(concurrentDbPath);
            Assert.True(File.Exists(concurrentDbPath));
        })).ToArray();

        await Task.WhenAll(tasks);

        using var verifyDb = KnowledgeDb.Initialize(concurrentDbPath);
        var repo = new KnowledgeRepository(verifyDb);
        Assert.Equal(0, await repo.CountAsync());
    }

    [Fact]
    public async Task GetProjectContext_MaxChars_RespectsPriorityOrder_AndSharesReadCache()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var repo = new MemoryRepository(db);
        var cache = new ReadCache(db);
        var tools = new MemoryTools(repo, embeddingProvider: null, cache: cache);

        await tools.Remember("Active goal checkpoint S2/4 in progress with verified tests.", "checkpoint", project: "budget-app", slot: "active-goal");
        for (var i = 1; i <= 5; i++)
        {
            await tools.Remember($"Handoff item {i}: " + new string('H', 160), "handoff", project: "budget-app");
            await tools.Remember($"Decision item {i}: " + new string('D', 160), "decision", project: "budget-app");
            await tools.Remember($"Global preference {i}: " + new string('P', 160), "preference", project: "global");
        }

        // Uncapped fetch populates ReadCache
        var full = await tools.GetProjectContext("budget-app", limit_per_section: 5, max_chars: 32000);
        Assert.Single(full.ActiveCheckpoints);
        Assert.Equal(5, full.ActiveHandoffsAndTodos.Count);
        Assert.Equal(5, full.ProjectDecisionsAndGotchas.Count);
        Assert.Equal(5, full.GlobalPreferences.Count);
        Assert.Equal(0, cache.HitCount);

        // Tight budget (1000 chars) hits the exact same ReadCache entry and preserves checkpoints first
        var tight = await tools.GetProjectContext("budget-app", limit_per_section: 5, max_chars: 1000);
        Assert.Equal(1, cache.HitCount);
        Assert.Single(tight.ActiveCheckpoints);
        var totalReturned = tight.ActiveCheckpoints.Count
            + tight.ActiveHandoffsAndTodos.Count
            + tight.ProjectDecisionsAndGotchas.Count
            + tight.GlobalPreferences.Count;
        Assert.True(totalReturned < 16, $"Expected tight budget to trim sections, got {totalReturned} items");
        Assert.True(tight.ActiveHandoffsAndTodos.Count >= tight.GlobalPreferences.Count);
    }

    [Fact]
    public void KnowledgePrompts_CaptureDecisionAndLeanReview_IncludeEvidenceAndMinimalDiffRules()
    {
        var capture = KnowledgePrompts.CaptureDecision("knowledge-mcp", "Use SQLite WAL");
        var captureText = Assert.IsType<TextContentBlock>(capture.Content).Text;
        Assert.Contains("Evidence-only rule", captureText);
        Assert.Contains("secrets", captureText);

        var review = KnowledgePrompts.LeanReview("knowledge-mcp", "git diff HEAD~1");
        var reviewText = Assert.IsType<TextContentBlock>(review.Content).Text;
        Assert.Contains("[PROVEN]", reviewText);
        Assert.Contains("[HYPOTHESIS]", reviewText);
        Assert.Contains("Minimal-change check", reviewText);
        Assert.Contains("trust-boundary validation", reviewText);
    }
}
