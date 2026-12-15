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

        // (a) Verify backup created, user_version=2, body_md is last column, rid preserved
        Assert.True(File.Exists(_dbPath + ".pre-schema-v1.bak"));

        await using (var conn = db.OpenConnection())
        {
            await using (var uv = conn.CreateCommand())
            {
                uv.CommandText = "PRAGMA user_version;";
                Assert.Equal(2, Convert.ToInt32(await uv.ExecuteScalarAsync()));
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

    [Fact]
    public async Task SchemaV1Db_UpgradesToSchemaV2_CreatesV2Backup_BackfillsDualFtsAndDocLinks_AndKeepsBodyLast()
    {
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        await using (var raw = new SqliteConnection(connStr))
        {
            await raw.OpenAsync();
            await using var cmd = raw.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE knowledge_docs (
                    rid INTEGER PRIMARY KEY,
                    id TEXT NOT NULL UNIQUE,
                    kind TEXT NOT NULL,
                    title TEXT NOT NULL,
                    source_url TEXT,
                    published_at TEXT NOT NULL,
                    collected_at TEXT NOT NULL,
                    one_line_summary TEXT NOT NULL,
                    tags TEXT NOT NULL,
                    est_tokens INTEGER NOT NULL DEFAULT 0,
                    headings_preview TEXT,
                    body_md TEXT NOT NULL
                );
                CREATE TABLE agent_memories (
                    rid INTEGER PRIMARY KEY,
                    id TEXT NOT NULL UNIQUE,
                    project TEXT NOT NULL,
                    category TEXT NOT NULL,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    expires_at TEXT,
                    valid_to TEXT,
                    superseded_by TEXT,
                    related_files TEXT,
                    fact TEXT NOT NULL
                );
                CREATE TABLE kv_meta (key TEXT PRIMARY KEY, value INTEGER NOT NULL);
                INSERT INTO kv_meta(key, value) VALUES ('write_gen', 5);
                INSERT INTO knowledge_docs (rid, id, kind, title, source_url, published_at, collected_at, one_line_summary, tags, est_tokens, headings_preview, body_md)
                VALUES
                  (1, 'note:target', 'note', 'SQLite 캐시 설계', NULL, '2026-12-01T00:00:00.000Z', '2026-12-01T00:00:00.000Z', '캐시 요약', 'sqlite,cache', 20, 'Overview', '# SQLite 캐시 설계\n\n## Overview\n로컬 검색 및 캐시 전략'),
                  (2, 'note:linker', 'note', '링크 문서', NULL, '2026-12-02T00:00:00.000Z', '2026-12-02T00:00:00.000Z', '참고 문서', 'adr', 15, NULL, '# 링크 문서\n\n자세한 내용은 [[note:target]] 참고.');
                INSERT INTO agent_memories (rid, id, project, category, created_at, updated_at, expires_at, valid_to, superseded_by, related_files, fact)
                VALUES
                  (1, 'mem:v1', 'app', 'decision', '2026-12-01T00:00:00.000Z', '2026-12-01T00:00:00.000Z', NULL, NULL, NULL, 'src/Storage/KnowledgeDb.cs', 'Use Dual-FTS5 for 2-char Korean search.');
                PRAGMA user_version = 1;
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        using var db = KnowledgeDb.Initialize(_dbPath);

        Assert.True(File.Exists(_dbPath + ".pre-schema-v2.bak"));
        Assert.Equal(2, db.GetSchemaVersion());

        await using (var conn = db.OpenConnection(loadVec: false))
        {
            var docCols = new List<string>();
            await using var info = conn.CreateCommand();
            info.CommandText = "PRAGMA table_info(knowledge_docs);";
            await using var r = await info.ExecuteReaderAsync();
            while (await r.ReadAsync())
            {
                docCols.Add(r.GetString(1));
            }

            Assert.Equal("rid", docCols[0]);
            Assert.Equal("body_md", docCols[^1]);
        }

        var docsRepo = new KnowledgeRepository(db);
        var memRepo = new MemoryRepository(db);

        var twoCharKo = await docsRepo.SearchAsync("검색", limit: 5);
        Assert.Contains(twoCharKo, d => d.Id == "note:target");

        var backlinks = await docsRepo.GetBacklinksAsync("note:target");
        Assert.Equal(["note:linker"], backlinks);

        var hashes = await docsRepo.GetContentHashesAsync();
        Assert.Equal(2, hashes.Count);

        var memByFile = await memRepo.RecallAsync("KnowledgeDb", queryEmbedding: null, project: "app");
        Assert.Single(memByFile, m => m.Id == "mem:v1");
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
