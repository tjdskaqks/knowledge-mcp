using KnowledgeMcp.Mcp;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Tests;

public sealed class ReadCacheTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public ReadCacheTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-cache-{Guid.NewGuid():N}");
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
    public async Task ReadCache_HitsOnRepeat_InvalidatesOnSameAndCrossProcessWrite_AndRefreshesStaleFlags()
    {
        using var dbA = KnowledgeDb.Initialize(_dbPath);
        var docsRepoA = new KnowledgeRepository(dbA);
        var memRepoA = new MemoryRepository(dbA);
        var cacheA = new ReadCache(dbA);
        var docToolsA = new KnowledgeTools(docsRepoA, embeddingProvider: null, cache: cacheA);
        var memToolsA = new MemoryTools(memRepoA, embeddingProvider: null, cache: cacheA);

        var trackedFile = Path.Combine(_tempDir, "Tracked.cs");
        await File.WriteAllTextAsync(trackedFile, "// v1");
        File.SetLastWriteTimeUtc(trackedFile, DateTime.UtcNow.AddMinutes(-5));

        await docToolsA.AddNote("Cache Guide", "# Cache Guide\n\n## Details\nCross-process SQLite cache invalidation.", "cache,sqlite");
        await memToolsA.Remember("Tracked file rule.", "decision", project: "app", related_files: trackedFile);

        // 1. Same query twice -> HitCount increments to 1
        var r1 = await docToolsA.SearchTechRadar("Cache");
        var r2 = await docToolsA.SearchTechRadar("  cache  ");
        Assert.Single(r1);
        Assert.Single(r2);
        Assert.Equal(1, cacheA.HitCount);

        // 2. Same-process write invalidates cache -> miss
        await docToolsA.AddNote("Cache Guide Two", "# Cache Guide Two\n\n## Extra\nSecond cache doc.", "cache");
        var r3 = await docToolsA.SearchTechRadar("Cache");
        Assert.Equal(2, r3.Count);
        Assert.Equal(1, cacheA.HitCount);

        // 3. Cross-process write via separate KnowledgeDb instance invalidates cache -> miss!
        using (var dbB = KnowledgeDb.Initialize(_dbPath))
        {
            var docToolsB = new KnowledgeTools(new KnowledgeRepository(dbB));
            await docToolsB.AddNote("Cache Guide Three", "# Cache Guide Three\n\n## Cross\nWritten by another process.", "cache");
        }

        var r4 = await docToolsA.SearchTechRadar("Cache");
        Assert.Equal(3, r4.Count);
        Assert.Equal(1, cacheA.HitCount);

        // 4. Cached recall & context still refresh isStale live when tracked file changes!
        var m1 = await memToolsA.Recall("Tracked", project: "app");
        var m2 = await memToolsA.Recall("Tracked", project: "app");
        Assert.Equal(2, cacheA.HitCount);
        Assert.Equal(false, Assert.Single(m2).IsStale);

        File.SetLastWriteTimeUtc(trackedFile, DateTime.UtcNow.AddMinutes(2));

        var m3 = await memToolsA.Recall("Tracked", project: "app");
        Assert.Equal(3, cacheA.HitCount); // still a cache hit, yet isStale refreshed!
        Assert.Equal(true, Assert.Single(m3).IsStale);

        var ctx1 = await memToolsA.GetProjectContext("app");
        var ctx2 = await memToolsA.GetProjectContext("app");
        Assert.Equal(4, cacheA.HitCount);
        Assert.Equal(true, Assert.Single(ctx2.ProjectDecisionsAndGotchas).IsStale);

        // 5. Short TTL expiry forces cache miss even when write_gen is unchanged
        var shortTtlCache = new ReadCache(dbA, ttl: TimeSpan.FromMilliseconds(25));
        var shortTools = new KnowledgeTools(docsRepoA, embeddingProvider: null, cache: shortTtlCache);
        _ = await shortTools.GetRecent(since_days: 7, limit: 5);
        _ = await shortTools.GetRecent(since_days: 7, limit: 5);
        Assert.Equal(1, shortTtlCache.HitCount);
        await Task.Delay(50);
        _ = await shortTools.GetRecent(since_days: 7, limit: 5);
        Assert.Equal(1, shortTtlCache.HitCount);
    }
}
