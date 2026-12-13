using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Mcp;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Storage;
using Microsoft.Data.Sqlite;

namespace KnowledgeMcp.Tests;

public sealed class PerformanceAndDedupTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public PerformanceAndDedupTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-perf-{Guid.NewGuid():N}");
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
    public async Task P1_LegacyDbBackfillsPrecomputedMetadata_AndMatchesTextFormattingExactly()
    {
        var bodyWithManyHeadings = """
            # Legacy Architecture Doc

            ## 1. Overview, Scope & Goals
            Intro text about AI and SQLite WAL mode.

            ## 2. Storage Engine
            Details on FTS5 trigram indexing.

            ## 3. Vector Search
            Cosine KNN via sqlite-vec.

            ## 4. 한국어 헤딩, 쉼표 포함
            한글 검색 테스트 문단입니다.

            ## 5. Caching
            In-process LRU cache design.

            ## 6. Deployment
            Single-file binary packaging.

            ## 7. Extra Heading Beyond Preview Limit
            Should not appear in 6-item preview.
            """;

        var bodyWithoutHeadings = "Plain summary note about C# without markdown section headings.";

        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        // Seed v2.0 schema WITHOUT est_tokens / headings_preview columns
        await using (var rawConn = new SqliteConnection(connStr))
        {
            await rawConn.OpenAsync();
            await using var cmd = rawConn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE knowledge_docs (
                    id TEXT PRIMARY KEY,
                    kind TEXT NOT NULL,
                    title TEXT NOT NULL,
                    source_url TEXT,
                    published_at TEXT NOT NULL,
                    one_line_summary TEXT NOT NULL,
                    tags TEXT NOT NULL,
                    body_md TEXT NOT NULL,
                    collected_at TEXT NOT NULL
                );
                INSERT INTO knowledge_docs (id, kind, title, source_url, published_at, one_line_summary, tags, body_md, collected_at)
                VALUES
                  ('note:legacy-many', 'note', 'Legacy Many Headings', NULL, '2026-12-01T00:00:00.000Z', 'Many headings summary', 'adr,sqlite', $b1, '2026-12-01T00:00:00.000Z'),
                  ('note:legacy-plain', 'note', 'Legacy Plain', NULL, '2026-12-02T00:00:00.000Z', 'Plain summary', 'note', $b2, '2026-12-02T00:00:00.000Z');
                """;
            cmd.Parameters.AddWithValue("$b1", bodyWithManyHeadings);
            cmd.Parameters.AddWithValue("$b2", bodyWithoutHeadings);
            await cmd.ExecuteNonQueryAsync();
        }

        using var db = KnowledgeDb.Initialize(_dbPath);
        var repo = new KnowledgeRepository(db);

        // Verify backfilled legacy rows via GetRecentAsync
        var recent = await repo.GetRecentAsync(sinceDays: 3650, limit: 10);
        var many = Assert.Single(recent, d => d.Id == "note:legacy-many");
        var plain = Assert.Single(recent, d => d.Id == "note:legacy-plain");

        Assert.Equal(TextFormatting.EstimateTokens(bodyWithManyHeadings), many.EstTokens);
        Assert.Equal(TextFormatting.ExtractHeadings(bodyWithManyHeadings).Take(6).ToArray(), many.Headings);
        Assert.Equal(TextFormatting.EstimateTokens(bodyWithoutHeadings), plain.EstTokens);
        Assert.Null(plain.Headings);

        // Verify newly upserted doc through FTS5 and 2-char LIKE fallback
        var newBody = "# Fresh Doc\n\n## Alpha, Beta\nAI C# guide.\n\n## Gamma\nMore text.";
        await repo.UpsertAsync(new KnowledgeDocument(
            Id: "note:fresh-doc",
            Kind: "note",
            Title: "Fresh Doc",
            SourceUrl: null,
            PublishedAt: DateTimeOffset.UtcNow,
            OneLineSummary: "Fresh doc summary",
            Tags: "adr",
            BodyMd: newBody,
            CollectedAt: DateTimeOffset.UtcNow));

        var ftsHits = await repo.SearchAsync("Fresh", limit: 5);
        var ftsItem = Assert.Single(ftsHits, d => d.Id == "note:fresh-doc");
        Assert.Equal(TextFormatting.EstimateTokens(newBody), ftsItem.EstTokens);
        Assert.Equal(["Alpha, Beta", "Gamma"], ftsItem.Headings);

        var likeHits = await repo.SearchAsync("C#", limit: 5);
        var likeItem = Assert.Single(likeHits, d => d.Id == "note:fresh-doc");
        Assert.Equal(TextFormatting.EstimateTokens(newBody), likeItem.EstTokens);
        Assert.Equal(["Alpha, Beta", "Gamma"], likeItem.Headings);
    }

    [Fact]
    public async Task P2_P3_P4_P5_OnnxCacheWarmupAndBatchEmbedding_MatchSingleInference()
    {
        var modelDir = LocalOnnxEmbeddingProvider.ResolveDefaultModelDirectory();
        if (!LocalOnnxEmbeddingProvider.IsModelAvailable(modelDir))
        {
            return;
        }

        using var provider = new LocalOnnxEmbeddingProvider(modelDir);

        // P2: Warmup
        await provider.WarmupAsync();
        var countAfterWarmup = provider.InferenceCallCount;
        Assert.True(countAfterWarmup >= 1);

        // P3: Query LRU cache hit (whitespace-normalized) + defensive copy
        var v1 = await provider.EmbedQueryAsync("  SQLite   WAL  하이브리드  ");
        var countAfterFirst = provider.InferenceCallCount;
        Assert.Equal(countAfterWarmup + 1, countAfterFirst);

        var v1Snapshot = (float[])v1.Clone();
        v1[0] = -999f; // mutate caller array; cache must remain intact

        var v2 = await provider.EmbedQueryAsync("SQLite WAL 하이브리드");
        Assert.Equal(countAfterFirst, provider.InferenceCallCount); // cache hit: no inference!
        Assert.Equal(v1Snapshot, v2);

        // P5: Batch passage embedding matches single inference with cosine > 0.999
        string[] texts =
        [
            "SQLite WAL mode enables concurrent readers and writers.",
            "한국어와 English가 섞인 짧은 문서입니다.",
            "C# 14 primary constructors, collection expressions, and Span<T> reduce heap allocations in high-throughput local MCP servers significantly.",
            "Short",
            "ONNX Runtime batching pads shorter sequences with XLM-R pad token ID 1 and excludes padded positions from mean pooling."
        ];

        var batched = await provider.EmbedPassagesAsync(texts, batchSize: 3);
        Assert.Equal(texts.Length, batched.Count);

        for (var i = 0; i < texts.Length; i++)
        {
            var single = await provider.EmbedPassageAsync(texts[i]);
            var cosine = CosineSimilarity(single, batched[i]);
            Assert.True(cosine > 0.999f, $"Batch vs single cosine too low for item {i}: {cosine:F6}");
        }
    }

    [Fact]
    public async Task P6_ThrottledPrune_HidesExpiredMemoriesImmediately_AndCreatesPartialIndex()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var repo = new MemoryRepository(db);

        // Verify partial index exists
        await using (var conn = db.OpenConnection())
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='index' AND name='idx_agent_memories_expires';";
            var idxCount = Convert.ToInt32(await cmd.ExecuteScalarAsync());
            Assert.Equal(1, idxCount);
        }

        // Trigger initial throttled prune window with a read
        _ = await repo.GetProjectContextAsync("app");

        // Now insert an already-expired memory (nowOverride in the past) and a fresh memory
        await repo.RememberAsync(
            fact: "Expired handoff from last week.",
            category: "handoff",
            project: "app",
            ttlDays: 1,
            nowOverride: DateTimeOffset.UtcNow.AddDays(-5));

        await repo.RememberAsync(
            fact: "Active handoff for today.",
            category: "handoff",
            project: "app",
            ttlDays: 7);

        // Even within the 60s prune throttle window, expired memories MUST NOT appear in reads
        var ctx = await repo.GetProjectContextAsync("app");
        Assert.Single(ctx.ActiveHandoffsAndTodos);
        Assert.Contains("Active handoff", ctx.ActiveHandoffsAndTodos[0].Fact);

        var recalled = await repo.RecallAsync("handoff", queryEmbedding: null, project: "app");
        Assert.Single(recalled);
        Assert.Contains("Active handoff", recalled[0].Fact);

        var allActive = await repo.GetAllActiveMemoriesAsync();
        Assert.Single(allActive);
        Assert.Contains("Active handoff", allActive[0].Fact);
    }

    [Fact]
    public async Task P7_ParallelHybridOverload_MatchesSequentialOrder()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var docsRepo = new KnowledgeRepository(db);
        var memRepo = new MemoryRepository(db);

        var now = DateTimeOffset.UtcNow;
        var vecA = MakeUnitVector(1);
        var vecB = MakeUnitVector(2);

        await docsRepo.UpsertBatchAsync([
            new KnowledgeDocument("note:a", "note", "Alpha SQLite Guide", null, now, "SQLite WAL tuning", "sqlite", "## WAL\nDetails", now),
            new KnowledgeDocument("note:b", "note", "Beta Caching Guide", null, now.AddMinutes(-1), "Cache strategy", "cache", "## Cache\nDetails", now)
        ]);
        if (db.VectorEnabled)
        {
            await docsRepo.UpsertVectorBatchAsync([("note:a", vecA), ("note:b", vecB)]);
        }

        var seqDocs = await docsRepo.SearchHybridAsync("SQLite", vecA, kind: null, limit: 5);
        var parDocs = await docsRepo.SearchHybridAsync("SQLite", _ => Task.FromResult(vecA), kind: null, limit: 5);
        Assert.Equal(seqDocs.Select(static d => d.Id), parDocs.Select(static d => d.Id));

        await memRepo.RememberAsync("Use SQLite WAL mode.", "decision", "app", embedding: vecA);
        await memRepo.RememberAsync("Use LRU cache.", "decision", "app", embedding: vecB);

        var seqMem = await memRepo.RecallAsync("SQLite", vecA, project: "app", limit: 5);
        var parMem = await memRepo.RecallAsync("SQLite", _ => Task.FromResult(vecA), project: "app", limit: 5);
        Assert.Equal(seqMem.Select(static m => m.Id), parMem.Select(static m => m.Id));
    }

    [Fact]
    public void D1_RankFusion_AppliesRrfBoostAndDescendingTieBreak()
    {
        var a = new TestItem("a", "2026-12-01T00:00:00.000Z", "global");
        var b = new TestItem("b", "2026-12-05T00:00:00.000Z", "app");
        var c = new TestItem("c", "2026-12-03T00:00:00.000Z", "global");

        // 'b' appears in both lists -> highest combined RRF score
        var fused = RankFusion.Fuse(
            lexical: [a, b],
            semantic: [c, b],
            idSelector: static x => x.Id,
            tieBreakDescSelector: static x => x.Ts,
            limit: 2);
        Assert.Equal(["b", "c"], fused.Select(static x => x.Id).ToArray());

        // With project boost on 'b', even single-list tie breaks toward boosted item
        var boosted = RankFusion.Fuse(
            lexical: [a],
            semantic: [b],
            idSelector: static x => x.Id,
            tieBreakDescSelector: static x => x.Ts,
            limit: 2,
            boost: static x => x.Project == "app" ? 0.002 : 0.0);
        Assert.Equal(["b", "a"], boosted.Select(static x => x.Id).ToArray());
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

    private static float CosineSimilarity(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        float dot = 0f, na = 0f, nb = 0f;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return dot / (MathF.Sqrt(na) * MathF.Sqrt(nb));
    }

    private sealed record TestItem(string Id, string Ts, string Project);
}
