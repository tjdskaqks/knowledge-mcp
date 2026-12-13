using KnowledgeMcp.Memory;
using KnowledgeMcp.Storage;
using Microsoft.Data.Sqlite;

namespace KnowledgeMcp.Tests;

public sealed class SchemaMigrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public SchemaMigrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-schema-{Guid.NewGuid():N}");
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
    public async Task LegacyV11AndV20Db_MigratesToSchemaV1_PreservesRowIds_ReordersBodyLast_AndCreatesBackup()
    {
        var body1 = "# Legacy Doc 1\n\n## Intro\nSQLite WAL details.\n\n## Tuning\nCache settings.";
        var body2 = "# Legacy Doc 2\n\n## Korean\n한국어 검색 검증 문서입니다.";

        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        // Seed legacy v1.1 schema (no related_files on agent_memories, no est_tokens/headings_preview on knowledge_docs)
        await using (var raw = new SqliteConnection(connStr))
        {
            await raw.OpenAsync();
            await using var cmd = raw.CreateCommand();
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
                INSERT INTO knowledge_docs (rowid, id, kind, title, source_url, published_at, one_line_summary, tags, body_md, collected_at)
                VALUES
                  (10, 'note:doc-1', 'note', 'Legacy Doc 1', NULL, '2026-12-01T00:00:00.000Z', 'WAL summary', 'sqlite', $b1, '2026-12-01T00:00:00.000Z'),
                  (25, 'note:doc-2', 'note', 'Legacy Doc 2', NULL, '2026-12-02T00:00:00.000Z', 'Korean summary', 'ko', $b2, '2026-12-02T00:00:00.000Z');

                CREATE TABLE agent_memories (
                    id TEXT PRIMARY KEY,
                    project TEXT NOT NULL,
                    category TEXT NOT NULL,
                    fact TEXT NOT NULL,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    expires_at TEXT
                );
                INSERT INTO agent_memories (rowid, id, project, category, fact, created_at, updated_at, expires_at)
                VALUES
                  (7, 'mem:legacy-7', 'app', 'decision', 'Use SQLite WAL mode.', '2026-12-01T00:00:00.000Z', '2026-12-01T00:00:00.000Z', NULL);
                """;
            cmd.Parameters.AddWithValue("$b1", body1);
            cmd.Parameters.AddWithValue("$b2", body2);
            await cmd.ExecuteNonQueryAsync();
        }

        // Seed a vec0 mapping before migration if vec0 is available
        var probeDb = KnowledgeDb.Initialize(Path.Combine(_tempDir, "probe.sqlite"));
        var vecPath = probeDb.VecExtensionPath;
        probeDb.Dispose();

        var vec1 = MakeUnitVector(101);
        var vec2 = MakeUnitVector(202);
        if (!string.IsNullOrEmpty(vecPath))
        {
            await using var rawVec = new SqliteConnection(connStr);
            await rawVec.OpenAsync();
            rawVec.EnableExtensions();
            rawVec.LoadExtension(vecPath);
            await using var vc = rawVec.CreateCommand();
            vc.CommandText = $"""
                CREATE VIRTUAL TABLE knowledge_vec USING vec0(
                    doc_rowid INTEGER PRIMARY KEY,
                    embedding float[{KnowledgeDb.EmbeddingDimensions}] distance_metric=cosine
                );
                INSERT INTO knowledge_vec(doc_rowid, embedding) VALUES (10, $v1), (25, $v2);
                """;
            vc.Parameters.Add("$v1", SqliteType.Blob).Value = System.Runtime.InteropServices.MemoryMarshal.AsBytes(vec1.AsSpan()).ToArray();
            vc.Parameters.Add("$v2", SqliteType.Blob).Value = System.Runtime.InteropServices.MemoryMarshal.AsBytes(vec2.AsSpan()).ToArray();
            await vc.ExecuteNonQueryAsync();
        }

        // Migrate!
        using var db = KnowledgeDb.Initialize(_dbPath);

        // (a) Verify backup created, user_version=1, body_md is last column, rid preserved
        Assert.True(File.Exists(_dbPath + ".pre-schema-v1.bak"));

        await using (var conn = db.OpenConnection())
        {
            await using (var uv = conn.CreateCommand())
            {
                uv.CommandText = "PRAGMA user_version;";
                Assert.Equal(1, Convert.ToInt32(await uv.ExecuteScalarAsync()));
            }

            var docCols = new List<string>();
            await using (var info = conn.CreateCommand())
            {
                info.CommandText = "PRAGMA table_info(knowledge_docs);";
                await using var r = await info.ExecuteReaderAsync();
                while (await r.ReadAsync())
                {
                    docCols.Add(r.GetString(1));
                }
            }

            Assert.Equal("rid", docCols[0]);
            Assert.Equal("body_md", docCols[^1]);

            await using (var ridCmd = conn.CreateCommand())
            {
                ridCmd.CommandText = "SELECT rid FROM knowledge_docs WHERE id = 'note:doc-2';";
                Assert.Equal(25L, Convert.ToInt64(await ridCmd.ExecuteScalarAsync()));
            }

            await using (var mRidCmd = conn.CreateCommand())
            {
                mRidCmd.CommandText = "SELECT rid FROM agent_memories WHERE id = 'mem:legacy-7';";
                Assert.Equal(7L, Convert.ToInt64(await mRidCmd.ExecuteScalarAsync()));
            }

            await using (var idxCmd = conn.CreateCommand())
            {
                idxCmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type = 'index' AND name = 'idx_knowledge_docs_published';";
                Assert.Equal(1, Convert.ToInt32(await idxCmd.ExecuteScalarAsync()));
            }
        }

        var docsRepo = new KnowledgeRepository(db);
        var memRepo = new MemoryRepository(db);

        // FTS rebuilt + precomputed EstTokens/Headings accurate
        var fts = await docsRepo.SearchAsync("한국어", limit: 5);
        var hit = Assert.Single(fts);
        Assert.Equal("note:doc-2", hit.Id);
        Assert.Equal(TextFormatting.EstimateTokens(body2), hit.EstTokens);
        Assert.Equal(["Korean"], hit.Headings);

        var memHits = await memRepo.RecallAsync("SQLite", queryEmbedding: null, project: "app");
        Assert.Single(memHits, m => m.Id == "mem:legacy-7");

        // (b) Vector mapping preserved across migration
        if (db.VectorEnabled)
        {
            var hybrid = await docsRepo.SearchHybridAsync("WAL", vec1, kind: null, limit: 2);
            Assert.Equal("note:doc-1", hybrid[0].Id);
        }

        // (c) Idempotent second Initialize
        using var db2 = KnowledgeDb.Initialize(_dbPath);
        Assert.Equal(2, await new KnowledgeRepository(db2).CountAsync());

        // (e) VACUUM preserves rid, FTS, and vec mappings!
        await using (var vacConn = db.OpenConnection())
        await using (var vacCmd = vacConn.CreateCommand())
        {
            vacCmd.CommandText = "VACUUM;";
            await vacCmd.ExecuteNonQueryAsync();
        }

        await using (var verifyConn = db.OpenConnection())
        await using (var checkRid = verifyConn.CreateCommand())
        {
            checkRid.CommandText = "SELECT rid FROM knowledge_docs WHERE id = 'note:doc-2';";
            Assert.Equal(25L, Convert.ToInt64(await checkRid.ExecuteScalarAsync()));
        }

        Assert.Single(await docsRepo.SearchAsync("한국어", limit: 5), d => d.Id == "note:doc-2");
        if (db.VectorEnabled)
        {
            var postVac = await docsRepo.SearchHybridAsync("WAL", vec1, kind: null, limit: 2);
            Assert.Equal("note:doc-1", postVac[0].Id);
        }
    }

    [Fact]
    public async Task WriteGeneration_IncrementsOnDocUpsert_Remember_Forget_AndVectorUpsert()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var docsRepo = new KnowledgeRepository(db);
        var memRepo = new MemoryRepository(db);

        var g0 = await db.GetWriteGenerationAsync();
        Assert.Equal(0, g0);

        var now = DateTimeOffset.UtcNow;
        await docsRepo.UpsertAsync(new KnowledgeDocument("note:g1", "note", "Gen Test", null, now, "sum", "tag", "## H\nBody", now));
        var g1 = await db.GetWriteGenerationAsync();
        Assert.True(g1 > g0);

        // ON CONFLICT(id) DO UPDATE still works with UNIQUE constraint on id
        await docsRepo.UpsertAsync(new KnowledgeDocument("note:g1", "note", "Gen Test Updated", null, now, "sum2", "tag", "## H\nBody 2", now));
        var g1b = await db.GetWriteGenerationAsync();
        Assert.True(g1b > g1);
        Assert.Equal(1, await docsRepo.CountAsync());

        var rem = await memRepo.RememberAsync("Track write gen.", "decision", "app");
        var g2 = await db.GetWriteGenerationAsync();
        Assert.True(g2 > g1b);

        if (db.VectorEnabled)
        {
            await docsRepo.UpsertVectorAsync("note:g1", MakeUnitVector(7));
            var g3 = await db.GetWriteGenerationAsync();
            Assert.True(g3 > g2);
            g2 = g3;
        }

        await memRepo.ForgetAsync(rem.Memory.Id);
        var g4 = await db.GetWriteGenerationAsync();
        Assert.True(g4 > g2);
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
