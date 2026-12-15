using System.Text.Json;
using KnowledgeMcp.Cli;
using KnowledgeMcp.Collectors;
using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Mcp;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Security;
using KnowledgeMcp.Storage;
using Microsoft.Data.Sqlite;
using ModelContextProtocol.Protocol;

namespace KnowledgeMcp.Tests;

public sealed class V24PerformanceAndFeaturesTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public V24PerformanceAndFeaturesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-v24-{Guid.NewGuid():N}");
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
    public async Task DualFts5_TwoCharQueriesUseFtsIndex_SupportsRelaxedOr_AndCaps32Terms()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var repo = new KnowledgeRepository(db);
        var now = DateTimeOffset.UtcNow;

        await repo.UpsertBatchAsync([
            new KnowledgeDocument("note:ko-cache", "note", "SQLite 캐시 최적화", null, now, "로컬 검색과 캐시 튜닝 가이드", "sqlite,cache", "# SQLite 캐시\n\n로컬 검색 성능을 개선합니다. AI C# 지원.", now),
            new KnowledgeDocument("note:ko-compound", "note", "기상청 단기예보 연동", null, now.AddMinutes(-1), "기상청단기예보 파싱 규칙", "weather", "기상청단기예보 API 응답 캐싱.", now)
        ]);

        // 1. 2-char Korean & ASCII queries hit Dual-FTS5
        Assert.Single(await repo.SearchAsync("검색"), d => d.Id == "note:ko-cache");
        Assert.Single(await repo.SearchAsync("캐시"), d => d.Id == "note:ko-cache");
        Assert.Single(await repo.SearchAsync("AI"), d => d.Id == "note:ko-cache");
        Assert.Single(await repo.SearchAsync("C#"), d => d.Id == "note:ko-cache");

        // 2. EXPLAIN QUERY PLAN proves tokenized FTS5 is used (NOT SCAN knowledge_docs)
        await using (var conn = db.OpenConnection(loadVec: false))
        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = """
                EXPLAIN QUERY PLAN
                SELECT d.id
                FROM (
                    SELECT rowid, rank FROM knowledge_fts_tok WHERE knowledge_fts_tok MATCH '"검색"*' ORDER BY rank LIMIT 5
                ) f
                JOIN knowledge_docs d ON d.rowid = f.rowid;
                """;
            var plans = new List<string>();
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                plans.Add(reader.GetString(3));
            }

            Assert.Contains(plans, p => p.Contains("knowledge_fts_tok", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(plans, p => p.Contains("SCAN d", StringComparison.OrdinalIgnoreCase));
        }

        // 3. Mid-word Korean compound substring falls back cleanly to trigram FTS5
        Assert.Single(await repo.SearchAsync("단기예보"), d => d.Id == "note:ko-compound");

        // 4. Relaxed OR fallback returns match when 1 of 3 terms is missing (qmd#976)
        var relaxed = await repo.SearchAsync("SQLite 캐시 존재하지않는토큰");
        Assert.Contains(relaxed, d => d.Id == "note:ko-cache");

        // 5. 32-term query cap (context-mode#1330)
        var longLog = string.Join(" ", Enumerable.Range(1, 80).Select(i => $"token{i}"));
        var parsedTerms = KnowledgeRepository.ParseQueryTerms(longLog);
        Assert.Equal(KnowledgeRepository.MaxQueryTerms, parsedTerms.Length);
        _ = await repo.SearchAsync("SQLite " + longLog);
    }

    [Fact]
    public async Task PooledConnection_PreservesPragmasAcrossReopen_AndGenConnTracksCrossConnectionWrites()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);

        // Verify PRAGMA cache_size persists across pooled Close/Open (1-time physical connection init)
        SQLitePCL.sqlite3? firstHandle;
        await using (var c1 = db.OpenConnection(loadVec: false))
        {
            firstHandle = c1.Handle;
            await using var cmd = c1.CreateCommand();
            cmd.CommandText = "PRAGMA cache_size;";
            Assert.Equal(-16384L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }

        await using (var c2 = db.OpenConnection(loadVec: false))
        {
            Assert.Same(firstHandle, c2.Handle);
            await using var cmd = c2.CreateCommand();
            cmd.CommandText = "PRAGMA cache_size;";
            Assert.Equal(-16384L, Convert.ToInt64(await cmd.ExecuteScalarAsync()));
        }

        var g0 = db.GetWriteGenerationFast();
        Assert.Equal(g0, db.GetWriteGenerationFast()); // fast path hit

        // Cross-instance write immediately bumps PRAGMA data_version -> GetWriteGenerationFast() sees new gen!
        using (var db2 = KnowledgeDb.Initialize(_dbPath))
        {
            var repo2 = new KnowledgeRepository(db2);
            var now = DateTimeOffset.UtcNow;
            await repo2.UpsertAsync(new KnowledgeDocument("note:cross", "note", "Cross", null, now, "sum", "tag", "body", now));
        }

        var g1 = db.GetWriteGenerationFast();
        Assert.True(g1 > g0);
    }

    [Fact]
    public async Task InMemoryVectorIndex_MatchesSqliteVecRecall_PreFilters_AndReloadsOnWrite()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        if (!db.VectorEnabled)
        {
            return;
        }

        var docsRepo = new KnowledgeRepository(db);
        var memRepo = new MemoryRepository(db);
        var now = DateTimeOffset.UtcNow;

        var v1 = MakeUnitVector(11);
        var v2 = MakeUnitVector(22);
        var v3 = MakeUnitVector(33);

        await docsRepo.UpsertBatchAsync([
            new KnowledgeDocument("note:v1", "note", "Doc One", null, now, "One", "a", "Body one", now),
            new KnowledgeDocument("hn:v2", "hn", "Doc Two", "https://example.com", now, "Two", "b", "Body two", now),
            new KnowledgeDocument("note:v3", "note", "Doc Three", null, now, "Three", "c", "Body three", now)
        ]);
        await docsRepo.UpsertVectorBatchAsync([("note:v1", v1), ("hn:v2", v2)]);

        var hit1 = await db.VectorIndex.SearchDocsAsync(v1, validatedKind: null, limit: 2);
        Assert.NotNull(hit1);
        Assert.Equal("note:v1", hit1![0].Id);
        Assert.Equal(2, db.VectorIndex.LoadedDocVectorCount);

        // Pre-filter by kind='hn'
        var hnOnly = await db.VectorIndex.SearchDocsAsync(v2, validatedKind: "hn", limit: 2);
        Assert.NotNull(hnOnly);
        Assert.Single(hnOnly!);
        Assert.Equal("hn:v2", hnOnly[0].Id);

        // New vector write bumps write_gen -> SIMD index reloads automatically!
        await docsRepo.UpsertVectorAsync("note:v3", v3);
        var hit3 = await db.VectorIndex.SearchDocsAsync(v3, validatedKind: "note", limit: 2);
        Assert.NotNull(hit3);
        Assert.Equal("note:v3", hit3![0].Id);
        Assert.Equal(3, db.VectorIndex.LoadedDocVectorCount);

        // Memory SIMD search with file filter
        await memRepo.RememberAsync("Auth token refresh gotcha.", "gotcha", "app", embedding: v1, relatedFiles: "src/Auth.cs");
        await memRepo.RememberAsync("Cache tuning rule.", "decision", "app", embedding: v2, relatedFiles: "src/Cache.cs");

        var memSimd = await db.VectorIndex.SearchMemoriesAsync(
            v1,
            scopeProject: "app",
            category: "gotcha",
            file: "Auth.cs",
            dateStart: null,
            dateEnd: null,
            nowStr: KnowledgeRepository.FormatUtc(DateTimeOffset.UtcNow),
            limit: 5);
        Assert.NotNull(memSimd);
        Assert.Single(memSimd!);
        Assert.Contains("Auth token refresh", memSimd[0].Fact);
    }

    [Fact]
    public async Task SidecarQueryVectorCache_BypassesOnnxInitAcrossInstances()
    {
        var modelDir = LocalOnnxEmbeddingProvider.ResolveDefaultModelDirectory();
        if (!LocalOnnxEmbeddingProvider.IsModelAvailable(modelDir))
        {
            return;
        }

        var qcachePath = Path.Combine(_tempDir, "knowledge.qcache.sqlite");
        float[] firstVec;
        using (var p1 = new LocalOnnxEmbeddingProvider(modelDir, qcachePath))
        {
            firstVec = await p1.EmbedQueryAsync("SQLite WAL 하이브리드 검색");
            Assert.Equal(1, p1.InferenceCallCount);
            Assert.True(p1.PersistentQueryCacheCount() >= 1);
        }

        // Second fresh provider instance gets disk hit WITHOUT running ONNX inference (InferenceCallCount == 0)!
        using (var p2 = new LocalOnnxEmbeddingProvider(modelDir, qcachePath))
        {
            var secondVec = await p2.EmbedQueryAsync("  SQLite   WAL 하이브리드 검색 ");
            Assert.Equal(0, p2.InferenceCallCount);
            Assert.Equal(firstVec, secondVec);
        }
    }

    [Fact]
    public async Task GapClosure_BatchGetItem_LineSlice_Backlinks_MultiQuery_RecallFilters_AutoTimeline_StalePenalty_AndStats()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var docsRepo = new KnowledgeRepository(db);
        var memRepo = new MemoryRepository(db);
        var cache = new ReadCache(db);
        var docTools = new KnowledgeTools(docsRepo, embeddingProvider: null, cache: cache);
        var memTools = new MemoryTools(memRepo, embeddingProvider: null, cache: cache);

        // 1. Add linked notes -> verify backlinks
        var n1 = await docTools.AddNote("Core Storage ADR", "# Core Storage\nLine 2\nLine 3\nLine 4\nLine 5\n\n## Details\nSQLite WAL engine.", "adr,sqlite");
        var n2 = await docTools.AddNote("Cache Layer ADR", $"# Cache Layer\n\nBuilds on [[{n1.Id}]] for invalidation.", "adr,cache");

        var fetched1 = await docTools.GetItem(n1.Id);
        Assert.True(fetched1.Found);
        Assert.NotNull(fetched1.Backlinks);
        Assert.Equal([n2.Id], fetched1.Backlinks);

        // 2. Line slicing on get_item
        var sliced = await docTools.GetItem(n1.Id, from_line: 2, line_count: 3);
        Assert.True(sliced.Found);
        Assert.Contains("Line 2", sliced.BodyMd);
        Assert.Contains("Line 4", sliced.BodyMd);
        Assert.DoesNotContain("Line 5", sliced.BodyMd);
        Assert.Contains("lines 2-4", sliced.BodyMd);

        // 3. Batch multi-ID get_item
        var batch = await docTools.GetItem(ids: $"{n1.Id}, {n2.Id}, note:missing", max_chars: 4000);
        Assert.True(batch.Found);
        Assert.Equal("batch", batch.Id);
        Assert.NotNull(batch.Items);
        Assert.Equal(3, batch.Items!.Count);
        Assert.True(batch.Items[0].Found);
        Assert.True(batch.Items[1].Found);
        Assert.False(batch.Items[2].Found);

        // 4. Multi-query search_tech_radar in 1 round-trip
        var multiDocs = await docTools.SearchTechRadar(queries: ["SQLite WAL", "invalidation"], limit: 5, detail: "compact");
        Assert.Equal(2, multiDocs.Count);

        // 5. Ephemeral tag stripping (<persisted-output>, <system-reminder>)
        var stripped = ContentSecurityGuard.StripPrivateAndContextTags(
            "Keep <persisted-output>temp tool dump</persisted-output> and <system-reminder>hidden</system-reminder> end.");
        Assert.Equal("Keep  and  end.", stripped);

        // 6. Recall with file, date_start, date_end, detail="compact", queries[], and around_id="auto"
        var trackedFile = Path.Combine(_tempDir, "Engine.cs");
        await File.WriteAllTextAsync(trackedFile, "// v1");
        File.SetLastWriteTimeUtc(trackedFile, DateTime.UtcNow.AddMinutes(-10));

        var t0 = new DateTimeOffset(2026, 12, 10, 10, 0, 0, TimeSpan.Zero);
        var m1 = await memRepo.RememberAsync("Before anchor event on Engine.", "decision", "app", nowOverride: t0, relatedFiles: trackedFile);
        var m2 = await memRepo.RememberAsync("Anchor memory about Engine migration.", "gotcha", "app", nowOverride: t0.AddMinutes(5), relatedFiles: trackedFile);
        var m3 = await memRepo.RememberAsync("After anchor event on Router.", "decision", "app", nowOverride: t0.AddMinutes(10), relatedFiles: "src/Router.cs");

        var byFile = await memTools.Recall(query: "", project: "app", file: "Engine.cs", limit: 5);
        Assert.Equal(2, byFile.Count);

        var byDate = await memTools.Recall(query: "", project: "app", date_start: "2026-12-10T10:04:00.000Z", date_end: "2026-12-10T10:06:00.000Z", limit: 5);
        Assert.Single(byDate, x => x.Id == m2.Memory.Id);

        var autoTimeline = await memTools.Recall(query: "Anchor migration", project: "app", around_id: "auto", limit: 3);
        Assert.Equal(3, autoTimeline.Count);
        Assert.Equal([m1.Memory.Id, m2.Memory.Id, m3.Memory.Id], autoTimeline.Select(static x => x.Id).ToArray());

        var compactRecall = await memTools.Recall(queries: ["Engine", "Router"], project: "app", detail: "compact", limit: 5);
        Assert.Equal(3, compactRecall.Count);
        Assert.All(compactRecall, item => Assert.Null(item.RelatedFiles));

        // 7. isStale ranking penalty when both lexical & vector match
        if (db.VectorEnabled)
        {
            var staleFile = Path.Combine(_tempDir, "Stale.cs");
            var freshFile = Path.Combine(_tempDir, "Fresh.cs");
            await File.WriteAllTextAsync(staleFile, "// v2");
            await File.WriteAllTextAsync(freshFile, "// v1");
            var baseTs = DateTimeOffset.UtcNow.AddMinutes(-5);
            File.SetLastWriteTimeUtc(staleFile, DateTime.UtcNow.AddMinutes(2)); // newer than memory -> stale!
            File.SetLastWriteTimeUtc(freshFile, baseTs.UtcDateTime.AddMinutes(-5)); // older -> fresh!

            var vec = MakeUnitVector(77);
            var staleMem = await memRepo.RememberAsync("Shared ranking rule alpha.", "decision", "rankproj", embedding: vec, nowOverride: baseTs.AddSeconds(10), slot: "stale-item", relatedFiles: staleFile);
            var freshMem = await memRepo.RememberAsync("Shared ranking rule beta.", "decision", "rankproj", embedding: vec, nowOverride: baseTs, slot: "fresh-item", relatedFiles: freshFile);

            var ranked = await memRepo.RecallAsync("Shared ranking rule", vec, project: "rankproj", limit: 2);
            Assert.Equal(2, ranked.Count);
            Assert.Equal(freshMem.Memory.Id, ranked[0].Id);
            Assert.Equal(staleMem.Memory.Id, ranked[1].Id);
        }

        // 8. knowledge://stats static resource reports cache hits & estimated token savings
        var resources = new KnowledgeResources(docsRepo, memRepo, db, cache);
        var statsRes = await resources.GetStatsResource();
        var statsText = Assert.IsType<TextResourceContents>(statsRes).Text;
        using var statsDoc = JsonDocument.Parse(statsText);
        Assert.Equal(2, statsDoc.RootElement.GetProperty("schemaVersion").GetInt32());
        Assert.True(statsDoc.RootElement.GetProperty("estimatedCharsSaved").GetInt64() > 0);
        Assert.True(statsDoc.RootElement.GetProperty("estimatedTokensSaved").GetInt64() > 0);
    }

    [Fact]
    public async Task IncrementalImportNotes_SkipsUnchanged_AndDoctorFix_CleansOrphanVectorsAndTruncatesWal()
    {
        var notesDir = Path.Combine(_tempDir, "notes");
        Directory.CreateDirectory(notesDir);
        var fileA = Path.Combine(notesDir, "a.md");
        var fileB = Path.Combine(notesDir, "b.md");
        await File.WriteAllTextAsync(fileA, "# Note A\n\nBody A content.");
        await File.WriteAllTextAsync(fileB, "# Note B\n\nBody B content.");

        using var db = KnowledgeDb.Initialize(_dbPath);
        var docsRepo = new KnowledgeRepository(db);

        // Initial import
        var notes1 = await MarkdownNoteImporter.ImportDirectoryAsync(notesDir);
        await docsRepo.UpsertBatchAsync(notes1);
        var hashes1 = await docsRepo.GetContentHashesAsync();
        Assert.Equal(2, hashes1.Count);

        // Second pass with unchanged files: both hashes match -> 0 changed
        var notes2 = await MarkdownNoteImporter.ImportDirectoryAsync(notesDir);
        var changed2 = notes2.Where(n => !hashes1.TryGetValue(n.Id, out var h) || h != TextFormatting.ComputeContentHash(n.Title, n.Tags, n.BodyMd)).ToList();
        Assert.Empty(changed2);

        // Modify fileA -> only 1 changed
        await File.WriteAllTextAsync(fileA, "# Note A\n\nUpdated Body A content.");
        var notes3 = await MarkdownNoteImporter.ImportDirectoryAsync(notesDir);
        var changed3 = notes3.Where(n => !hashes1.TryGetValue(n.Id, out var h) || h != TextFormatting.ComputeContentHash(n.Title, n.Tags, n.BodyMd)).ToList();
        Assert.Single(changed3, n => n.Id == "note:a");

        // DeleteDocsByIds removes doc, links, hashes, and vec cleanly
        var deleted = await docsRepo.DeleteDocumentsByIdsAsync(["note:b"]);
        Assert.Equal(1, deleted);
        Assert.Equal(1, await docsRepo.CountAsync());

        // Seed an orphan vector row if vec0 enabled, then run doctor --fix --vacuum
        if (db.VectorEnabled)
        {
            await using var conn = db.OpenConnection(loadVec: true);
            await using var ins = conn.CreateCommand();
            ins.CommandText = "INSERT INTO knowledge_vec(doc_rowid, embedding) VALUES (999999, $v);";
            ins.Parameters.Add("$v", SqliteType.Blob).Value = System.Runtime.InteropServices.MemoryMarshal.AsBytes(MakeUnitVector(9).AsSpan()).ToArray();
            await ins.ExecuteNonQueryAsync();
        }

        var beforeFix = await SetupService.InspectHealthAsync(db);
        if (db.VectorEnabled)
        {
            Assert.Equal(1, beforeFix.OrphanDocVectors);
        }

        var fix = await SetupService.RunDoctorFixAsync(db, vacuum: true);
        Assert.True(fix.FtsRebuilt);
        Assert.True(fix.WalCheckpointed);
        Assert.True(fix.Optimized);
        Assert.True(fix.Vacuumed);
        if (db.VectorEnabled)
        {
            Assert.Equal(1, fix.OrphanDocVectorsRemoved);
        }

        var afterFix = await SetupService.InspectHealthAsync(db, fixApplied: fix);
        Assert.Equal(0, afterFix.OrphanDocVectors);
        Assert.Equal(2, afterFix.SchemaVersion);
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
