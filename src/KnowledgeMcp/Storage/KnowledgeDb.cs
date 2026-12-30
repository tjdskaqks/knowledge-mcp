using System.Globalization;
using System.Runtime.CompilerServices;
using KnowledgeMcp.Sync;
using Microsoft.Data.Sqlite;
using SQLitePCL;

namespace KnowledgeMcp.Storage;

public sealed class KnowledgeDb : IDisposable
{
    public const int EmbeddingDimensions = 384;
    public const int CurrentSchemaVersion = 3;
    public const string MaxValidityTs = "9999-12-31T23:59:59.999Z";
    public const string DefaultEmbeddingModelTag = "multilingual-e5-small@384d";
    private const long AutoWalCheckpointThresholdBytes = 16L * 1024L * 1024L;

    private static readonly ConditionalWeakTable<sqlite3, ConnectionInitState> ConnInitCache = new();

    private const string KnowledgeDocsTableSql = """
        CREATE TABLE IF NOT EXISTS knowledge_docs (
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
        """;

    private const string AgentMemoriesTableSql = """
        CREATE TABLE IF NOT EXISTS agent_memories (
            rid INTEGER PRIMARY KEY,
            id TEXT NOT NULL UNIQUE,
            project TEXT NOT NULL,
            category TEXT NOT NULL,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL,
            expires_at TEXT,
            valid_from TEXT,
            valid_to TEXT,
            superseded_by TEXT,
            related_files TEXT,
            slot_version INTEGER NOT NULL DEFAULT 1,
            hlc TEXT,
            device_id TEXT,
            sync_scope TEXT NOT NULL DEFAULT 'shared',
            deleted_at TEXT,
            parent_hash TEXT,
            reuse_count INTEGER NOT NULL DEFAULT 0,
            pinned INTEGER NOT NULL DEFAULT 0,
            detail_doc_id TEXT,
            fact TEXT NOT NULL
        );
        """;

    private const string AuxiliaryTablesV3Sql = """
        CREATE TABLE IF NOT EXISTS kv_text (
            key TEXT PRIMARY KEY,
            value TEXT NOT NULL
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS sync_applied_ops (
            op_id TEXT PRIMARY KEY,
            device_id TEXT NOT NULL,
            hlc TEXT NOT NULL,
            applied_at TEXT NOT NULL
        ) WITHOUT ROWID;

        CREATE TABLE IF NOT EXISTS sync_conflicts (
            conflict_id TEXT PRIMARY KEY,
            entity_id TEXT NOT NULL,
            local_hlc TEXT,
            remote_hlc TEXT,
            local_version INTEGER,
            remote_version INTEGER,
            remote_payload TEXT NOT NULL,
            reason TEXT NOT NULL,
            created_at TEXT NOT NULL
        ) WITHOUT ROWID;
        """;

    private const string AuxiliaryTablesV2Sql = """
        CREATE TABLE IF NOT EXISTS doc_links (
            src_id TEXT NOT NULL,
            dst_id TEXT NOT NULL,
            PRIMARY KEY (src_id, dst_id)
        ) WITHOUT ROWID;

        CREATE INDEX IF NOT EXISTS idx_doc_links_dst
            ON doc_links(dst_id, src_id);

        CREATE TABLE IF NOT EXISTS doc_content_hashes (
            doc_id TEXT PRIMARY KEY,
            content_hash TEXT NOT NULL
        ) WITHOUT ROWID;
        """;

    private const string IndexesTriggersAndFtsSql = """
        CREATE INDEX IF NOT EXISTS idx_knowledge_docs_kind_published
            ON knowledge_docs(kind, published_at DESC);

        CREATE INDEX IF NOT EXISTS idx_knowledge_docs_published
            ON knowledge_docs(published_at DESC);

        CREATE INDEX IF NOT EXISTS idx_agent_memories_proj_cat_updated
            ON agent_memories(project, category, updated_at DESC);

        CREATE INDEX IF NOT EXISTS idx_agent_memories_expires
            ON agent_memories(expires_at)
            WHERE expires_at IS NOT NULL;

        CREATE INDEX IF NOT EXISTS idx_agent_memories_active
            ON agent_memories(project, category, updated_at DESC)
            WHERE valid_to IS NULL;

        CREATE INDEX IF NOT EXISTS idx_agent_memories_proj_updated_active
            ON agent_memories(project, updated_at DESC)
            WHERE valid_to IS NULL;

        CREATE TABLE IF NOT EXISTS kv_meta (
            key TEXT PRIMARY KEY,
            value INTEGER NOT NULL
        );

        INSERT OR IGNORE INTO kv_meta(key, value) VALUES ('write_gen', 0);
        INSERT OR IGNORE INTO kv_meta(key, value) VALUES ('doc_write_gen', 0);
        INSERT OR IGNORE INTO kv_meta(key, value) VALUES ('mem_write_gen', 0);

        CREATE VIRTUAL TABLE IF NOT EXISTS knowledge_fts USING fts5(
            title,
            one_line_summary,
            tags,
            body_md,
            content='knowledge_docs',
            content_rowid='rowid',
            tokenize='trigram'
        );

        CREATE VIRTUAL TABLE IF NOT EXISTS knowledge_fts_tok USING fts5(
            title,
            one_line_summary,
            tags,
            body_md,
            content='knowledge_docs',
            content_rowid='rowid',
            tokenize="unicode61 tokenchars '#+'",
            prefix='2'
        );

        INSERT INTO knowledge_fts_tok(knowledge_fts_tok, rank) VALUES('rank', 'bm25(5.0, 2.0, 3.0, 1.0)');

        DROP TRIGGER IF EXISTS knowledge_docs_ai;
        CREATE TRIGGER knowledge_docs_ai AFTER INSERT ON knowledge_docs BEGIN
            INSERT INTO knowledge_fts(rowid, title, one_line_summary, tags, body_md)
            VALUES (new.rowid, new.title, new.one_line_summary, new.tags, new.body_md);
            INSERT INTO knowledge_fts_tok(rowid, title, one_line_summary, tags, body_md)
            VALUES (new.rowid, new.title, new.one_line_summary, new.tags, new.body_md);
        END;

        DROP TRIGGER IF EXISTS knowledge_docs_ad;
        CREATE TRIGGER knowledge_docs_ad AFTER DELETE ON knowledge_docs BEGIN
            INSERT INTO knowledge_fts(knowledge_fts, rowid, title, one_line_summary, tags, body_md)
            VALUES ('delete', old.rowid, old.title, old.one_line_summary, old.tags, old.body_md);
            INSERT INTO knowledge_fts_tok(knowledge_fts_tok, rowid, title, one_line_summary, tags, body_md)
            VALUES ('delete', old.rowid, old.title, old.one_line_summary, old.tags, old.body_md);
            DELETE FROM doc_links WHERE src_id = old.id;
            DELETE FROM doc_content_hashes WHERE doc_id = old.id;
        END;

        DROP TRIGGER IF EXISTS knowledge_docs_au;
        CREATE TRIGGER knowledge_docs_au AFTER UPDATE OF title, one_line_summary, tags, body_md ON knowledge_docs BEGIN
            INSERT INTO knowledge_fts(knowledge_fts, rowid, title, one_line_summary, tags, body_md)
            VALUES ('delete', old.rowid, old.title, old.one_line_summary, old.tags, old.body_md);
            INSERT INTO knowledge_fts(rowid, title, one_line_summary, tags, body_md)
            VALUES (new.rowid, new.title, new.one_line_summary, new.tags, new.body_md);
            INSERT INTO knowledge_fts_tok(knowledge_fts_tok, rowid, title, one_line_summary, tags, body_md)
            VALUES ('delete', old.rowid, old.title, old.one_line_summary, old.tags, old.body_md);
            INSERT INTO knowledge_fts_tok(rowid, title, one_line_summary, tags, body_md)
            VALUES (new.rowid, new.title, new.one_line_summary, new.tags, new.body_md);
        END;

        CREATE VIRTUAL TABLE IF NOT EXISTS agent_memories_fts USING fts5(
            project,
            category,
            fact,
            content='agent_memories',
            content_rowid='rowid',
            tokenize='trigram'
        );

        CREATE VIRTUAL TABLE IF NOT EXISTS agent_memories_fts_tok USING fts5(
            project,
            category,
            fact,
            related_files,
            content='agent_memories',
            content_rowid='rowid',
            tokenize="unicode61 tokenchars '#+'",
            prefix='2'
        );

        INSERT INTO agent_memories_fts_tok(agent_memories_fts_tok, rank) VALUES('rank', 'bm25(1.0, 1.0, 4.0, 2.0)');

        DROP TRIGGER IF EXISTS agent_memories_ai;
        CREATE TRIGGER agent_memories_ai AFTER INSERT ON agent_memories BEGIN
            INSERT INTO agent_memories_fts(rowid, project, category, fact)
            VALUES (new.rowid, new.project, new.category, new.fact);
            INSERT INTO agent_memories_fts_tok(rowid, project, category, fact, related_files)
            VALUES (new.rowid, new.project, new.category, new.fact, new.related_files);
        END;

        DROP TRIGGER IF EXISTS agent_memories_ad;
        CREATE TRIGGER agent_memories_ad AFTER DELETE ON agent_memories BEGIN
            INSERT INTO agent_memories_fts(agent_memories_fts, rowid, project, category, fact)
            VALUES ('delete', old.rowid, old.project, old.category, old.fact);
            INSERT INTO agent_memories_fts_tok(agent_memories_fts_tok, rowid, project, category, fact, related_files)
            VALUES ('delete', old.rowid, old.project, old.category, old.fact, old.related_files);
        END;

        DROP TRIGGER IF EXISTS agent_memories_au;
        CREATE TRIGGER agent_memories_au AFTER UPDATE OF project, category, fact, related_files ON agent_memories BEGIN
            INSERT INTO agent_memories_fts(agent_memories_fts, rowid, project, category, fact)
            VALUES ('delete', old.rowid, old.project, old.category, old.fact);
            INSERT INTO agent_memories_fts(rowid, project, category, fact)
            VALUES (new.rowid, new.project, new.category, new.fact);
            INSERT INTO agent_memories_fts_tok(agent_memories_fts_tok, rowid, project, category, fact, related_files)
            VALUES ('delete', old.rowid, old.project, old.category, old.fact, old.related_files);
            INSERT INTO agent_memories_fts_tok(rowid, project, category, fact, related_files)
            VALUES (new.rowid, new.project, new.category, new.fact, new.related_files);
        END;

        DROP TRIGGER IF EXISTS knowledge_docs_gen_ai;
        CREATE TRIGGER knowledge_docs_gen_ai AFTER INSERT ON knowledge_docs BEGIN
            UPDATE kv_meta SET value = value + 1 WHERE key IN ('write_gen', 'doc_write_gen');
        END;

        DROP TRIGGER IF EXISTS knowledge_docs_gen_ad;
        CREATE TRIGGER knowledge_docs_gen_ad AFTER DELETE ON knowledge_docs BEGIN
            UPDATE kv_meta SET value = value + 1 WHERE key IN ('write_gen', 'doc_write_gen');
        END;

        DROP TRIGGER IF EXISTS knowledge_docs_gen_au;
        CREATE TRIGGER knowledge_docs_gen_au AFTER UPDATE ON knowledge_docs BEGIN
            UPDATE kv_meta SET value = value + 1 WHERE key IN ('write_gen', 'doc_write_gen');
        END;

        DROP TRIGGER IF EXISTS agent_memories_gen_ai;
        CREATE TRIGGER agent_memories_gen_ai AFTER INSERT ON agent_memories BEGIN
            UPDATE kv_meta SET value = value + 1 WHERE key IN ('write_gen', 'mem_write_gen');
        END;

        DROP TRIGGER IF EXISTS agent_memories_gen_ad;
        CREATE TRIGGER agent_memories_gen_ad AFTER DELETE ON agent_memories BEGIN
            UPDATE kv_meta SET value = value + 1 WHERE key IN ('write_gen', 'mem_write_gen');
        END;

        DROP TRIGGER IF EXISTS agent_memories_gen_au;
        CREATE TRIGGER agent_memories_gen_au AFTER UPDATE ON agent_memories BEGIN
            UPDATE kv_meta SET value = value + 1 WHERE key IN ('write_gen', 'mem_write_gen');
        END;
        """;

    private readonly Lock _genLock = new();
    private readonly bool _isMemoryDb;
    private SqliteConnection? _memoryKeepAliveConn;
    private SqliteConnection? _genConn;
    private sqlite3_stmt? _stmtDataVersion;
    private sqlite3_stmt? _stmtWriteGen;
    private sqlite3_stmt? _stmtDocWriteGen;
    private sqlite3_stmt? _stmtMemWriteGen;
    private long _lastDataVersion = -1;
    private long _lastWriteGen = -1;
    private long _lastDocWriteGen = -1;
    private long _lastMemWriteGen = -1;
    private bool _disposed;

    public string DbPath { get; }
    public string ConnectionString { get; }
    public string? VecExtensionPath { get; }
    public bool VectorEnabled { get; private set; }
    public string DeviceId { get; private set; } = "local";
    public HybridLogicalClock Clock { get; private set; } = new("local");
    internal InMemoryVectorIndex VectorIndex { get; }

    private KnowledgeDb(string dbPath, string? vecExtensionPath)
    {
        _isMemoryDb = string.Equals(dbPath, ":memory:", StringComparison.OrdinalIgnoreCase);
        DbPath = _isMemoryDb ? ":memory:" : Path.GetFullPath(dbPath);
        if (!_isMemoryDb)
        {
            var dir = Path.GetDirectoryName(DbPath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }

        VecExtensionPath = ResolveVecExtensionPath(vecExtensionPath);
        if (_isMemoryDb)
        {
            var memName = $"kmcp_mem_{Guid.NewGuid():N}";
            ConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = memName,
                Mode = SqliteOpenMode.Memory,
                Cache = SqliteCacheMode.Shared,
                Pooling = true,
                DefaultTimeout = 5
            }.ToString();
            _memoryKeepAliveConn = new SqliteConnection(ConnectionString);
            _memoryKeepAliveConn.Open();
        }
        else
        {
            ConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = DbPath,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Default,
                Pooling = true,
                DefaultTimeout = 5
            }.ToString();
        }

        VectorIndex = new InMemoryVectorIndex(this);
    }

    public static KnowledgeDb Initialize(string dbPath, string? vecExtensionPath = null)
    {
        var db = new KnowledgeDb(dbPath, vecExtensionPath);
        db.Migrate();
        return db;
    }

    public SqliteConnection OpenConnection() => OpenConnection(loadVec: true);

    internal SqliteConnection OpenConnection(bool loadVec)
    {
        var connection = new SqliteConnection(ConnectionString);
        connection.Open();

        var handle = connection.Handle;
        if (handle is not null)
        {
            var state = ConnInitCache.GetOrCreateValue(handle);
            if (!state.PragmasApplied)
            {
                ApplyConnectionPragmas(connection);
                state.PragmasApplied = true;
            }

            if (loadVec && !string.IsNullOrEmpty(VecExtensionPath) && !state.VecLoaded)
            {
                connection.EnableExtensions();
                connection.LoadExtension(VecExtensionPath);
                state.VecLoaded = true;
            }

            return connection;
        }

        ApplyConnectionPragmas(connection);
        if (loadVec && !string.IsNullOrEmpty(VecExtensionPath))
        {
            connection.EnableExtensions();
            connection.LoadExtension(VecExtensionPath);
        }

        return connection;
    }

    public long GetWriteGenerationFast() => RefreshGenerationsFast().WriteGen;

    public long GetDocWriteGenerationFast() => RefreshGenerationsFast().DocWriteGen;

    public long GetMemWriteGenerationFast() => RefreshGenerationsFast().MemWriteGen;

    private (long WriteGen, long DocWriteGen, long MemWriteGen) RefreshGenerationsFast()
    {
        if (_isMemoryDb)
        {
            return ReadGenerationsFallback();
        }

        lock (_genLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);

            if (!EnsureGenConnectionLocked())
            {
                return ReadGenerationsFallback();
            }

            var dataVersion = StepScalarInt64(_stmtDataVersion!);
            if (dataVersion >= 0 && dataVersion == _lastDataVersion && _lastWriteGen >= 0)
            {
                return (_lastWriteGen, _lastDocWriteGen, _lastMemWriteGen);
            }

            var writeGen = Math.Max(0L, StepScalarInt64(_stmtWriteGen!));
            var docGen = Math.Max(0L, StepScalarInt64(_stmtDocWriteGen!));
            var memGen = Math.Max(0L, StepScalarInt64(_stmtMemWriteGen!));

            _lastDataVersion = dataVersion;
            _lastWriteGen = writeGen;
            _lastDocWriteGen = docGen;
            _lastMemWriteGen = memGen;
            return (writeGen, docGen, memGen);
        }
    }

    public Task<long> GetWriteGenerationAsync(CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(GetWriteGenerationFast());
    }

    public void ReleaseGenConnectionForMaintenance()
    {
        lock (_genLock)
        {
            ReleaseGenConnectionLocked();
        }
    }

    public long GetWalFileBytes()
    {
        if (_isMemoryDb)
        {
            return 0;
        }

        try
        {
            var walPath = DbPath + "-wal";
            return File.Exists(walPath) ? new FileInfo(walPath).Length : 0;
        }
        catch (IOException)
        {
            return 0;
        }
    }

    public int GetSchemaVersion()
    {
        using var conn = OpenConnection(loadVec: false);
        return ReadUserVersion(conn);
    }

    internal static async Task IncrementWriteGenerationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct = default,
        bool bumpDocs = true,
        bool bumpMemories = true)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = (bumpDocs, bumpMemories) switch
        {
            (true, true) => "UPDATE kv_meta SET value = value + 1 WHERE key IN ('write_gen', 'doc_write_gen', 'mem_write_gen');",
            (true, false) => "UPDATE kv_meta SET value = value + 1 WHERE key IN ('write_gen', 'doc_write_gen');",
            (false, true) => "UPDATE kv_meta SET value = value + 1 WHERE key IN ('write_gen', 'mem_write_gen');",
            _ => "UPDATE kv_meta SET value = value + 1 WHERE key = 'write_gen';"
        };
        await cmd.ExecuteNonQueryAsync(ct);
    }

    private static void ApplyConnectionPragmas(SqliteConnection connection)
    {
        using var pragma = connection.CreateCommand();
        pragma.CommandText = """
            PRAGMA busy_timeout = 5000;
            PRAGMA synchronous = NORMAL;
            PRAGMA cache_size = -16384;
            PRAGMA mmap_size = 268435456;
            PRAGMA temp_store = MEMORY;
            """;
        pragma.ExecuteNonQuery();
    }

    private bool EnsureGenConnectionLocked()
    {
        if (_genConn is not null
            && _stmtDataVersion is not null
            && _stmtWriteGen is not null
            && _stmtDocWriteGen is not null
            && _stmtMemWriteGen is not null)
        {
            return true;
        }

        ReleaseGenConnectionLocked();

        try
        {
            var connStr = new SqliteConnectionStringBuilder
            {
                DataSource = DbPath,
                Mode = SqliteOpenMode.ReadOnly,
                Cache = SqliteCacheMode.Default,
                Pooling = false,
                DefaultTimeout = 5
            }.ToString();

            var conn = new SqliteConnection(connStr);
            conn.Open();
            using (var busyCmd = conn.CreateCommand())
            {
                busyCmd.CommandText = "PRAGMA busy_timeout = 5000;";
                busyCmd.ExecuteNonQuery();
            }

            var handle = conn.Handle;
            if (handle is null)
            {
                conn.Dispose();
                return false;
            }

            var rc1 = raw.sqlite3_prepare_v2(handle, "PRAGMA data_version;", out var stmtDv);
            var rc2 = raw.sqlite3_prepare_v2(handle, "SELECT value FROM kv_meta WHERE key = 'write_gen' LIMIT 1;", out var stmtWg);
            var rc3 = raw.sqlite3_prepare_v2(handle, "SELECT value FROM kv_meta WHERE key = 'doc_write_gen' LIMIT 1;", out var stmtDg);
            var rc4 = raw.sqlite3_prepare_v2(handle, "SELECT value FROM kv_meta WHERE key = 'mem_write_gen' LIMIT 1;", out var stmtMg);

            if (rc1 != raw.SQLITE_OK || rc2 != raw.SQLITE_OK || rc3 != raw.SQLITE_OK || rc4 != raw.SQLITE_OK
                || stmtDv is null || stmtWg is null || stmtDg is null || stmtMg is null)
            {
                stmtMg?.Dispose();
                stmtDg?.Dispose();
                stmtWg?.Dispose();
                stmtDv?.Dispose();
                conn.Dispose();
                return false;
            }

            _genConn = conn;
            _stmtDataVersion = stmtDv;
            _stmtWriteGen = stmtWg;
            _stmtDocWriteGen = stmtDg;
            _stmtMemWriteGen = stmtMg;
            _lastDataVersion = -1;
            _lastWriteGen = -1;
            _lastDocWriteGen = -1;
            _lastMemWriteGen = -1;
            return true;
        }
        catch (SqliteException)
        {
            ReleaseGenConnectionLocked();
            return false;
        }
    }

    private static long StepScalarInt64(sqlite3_stmt stmt)
    {
        try
        {
            var rc = raw.sqlite3_step(stmt);
            return rc == raw.SQLITE_ROW ? raw.sqlite3_column_int64(stmt, 0) : -1L;
        }
        finally
        {
            raw.sqlite3_reset(stmt);
        }
    }

    private (long WriteGen, long DocWriteGen, long MemWriteGen) ReadGenerationsFallback()
    {
        using var connection = OpenConnection(loadVec: false);
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT key, value FROM kv_meta WHERE key IN ('write_gen', 'doc_write_gen', 'mem_write_gen');";
        long wg = 0, dg = 0, mg = 0;
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            var key = reader.GetString(0);
            var val = reader.GetInt64(1);
            switch (key)
            {
                case "write_gen":
                    wg = val;
                    break;
                case "doc_write_gen":
                    dg = val;
                    break;
                case "mem_write_gen":
                    mg = val;
                    break;
            }
        }

        return (wg, dg, mg);
    }

    private void ReleaseGenConnectionLocked()
    {
        _stmtMemWriteGen?.Dispose();
        _stmtMemWriteGen = null;
        _stmtDocWriteGen?.Dispose();
        _stmtDocWriteGen = null;
        _stmtWriteGen?.Dispose();
        _stmtWriteGen = null;
        _stmtDataVersion?.Dispose();
        _stmtDataVersion = null;
        _genConn?.Dispose();
        _genConn = null;
        _lastDataVersion = -1;
        _lastWriteGen = -1;
        _lastDocWriteGen = -1;
        _lastMemWriteGen = -1;
    }

    private void Migrate()
    {
        GuardAgainstOrphanSidecars();

        const int maxAttempts = 5;
        var backoffMs = 25;
        for (var attempt = 1; ; attempt++)
        {
            try
            {
                MigrateCore();
                EnsureOwnerOnlyPermissions();
                TryAutoCheckpointLargeWal();
                return;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 && attempt < maxAttempts)
            {
                Thread.Sleep(backoffMs);
                backoffMs *= 2;
            }
        }
    }

    private void TryAutoCheckpointLargeWal()
    {
        if (_isMemoryDb || GetWalFileBytes() <= AutoWalCheckpointThresholdBytes)
        {
            return;
        }

        try
        {
            using var conn = OpenConnection(loadVec: false);
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
            cmd.ExecuteNonQuery();
        }
        catch (SqliteException)
        {
            // Best-effort WAL truncation; never fail startup if another reader holds WAL.
        }
    }

    private void EnsureOwnerOnlyPermissions()
    {
        if (_isMemoryDb)
        {
            return;
        }

        if (OperatingSystem.IsLinux() || OperatingSystem.IsMacOS())
        {
            string[] candidates = [DbPath, DbPath + "-wal", DbPath + "-shm"];
            foreach (var path in candidates)
            {
                try
                {
                    if (File.Exists(path))
                    {
                        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
                {
                    // Best-effort on filesystems without POSIX mode bits.
                }
            }
        }
    }

    private void GuardAgainstOrphanSidecars()
    {
        if (_isMemoryDb || File.Exists(DbPath))
        {
            return;
        }

        var walExists = File.Exists(DbPath + "-wal");
        var shmExists = File.Exists(DbPath + "-shm");
        if (walExists || shmExists)
        {
            throw new InvalidOperationException(
                $"Orphan SQLite WAL/SHM sidecar detected without main database file '{DbPath}'. Move or restore the main database file before initializing to prevent silent data loss.");
        }
    }

    private void MigrateCore()
    {
        using var connection = OpenConnection(loadVec: true);
        using (var walCmd = connection.CreateCommand())
        {
            walCmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                """;
            walCmd.ExecuteNonQuery();
        }

        var currentVersion = ReadUserVersion(connection);
        if (currentVersion < CurrentSchemaVersion)
        {
            var hasDocs = TableExists(connection, "knowledge_docs");
            var hasMemories = TableExists(connection, "agent_memories");

            if (hasDocs || hasMemories)
            {
                var backupSuffix = currentVersion == 0 ? ".pre-schema-v1.bak" : $".pre-schema-v{CurrentSchemaVersion}.bak";
                CreatePreMigrationBackupIfNeeded(connection, backupSuffix);
            }

            using var tx = connection.BeginTransaction(deferred: false);
            var versionInTx = ReadUserVersion(connection, tx);
            if (versionInTx < CurrentSchemaVersion)
            {
                var hasDocsInTx = TableExists(connection, "knowledge_docs", tx);
                var hasMemoriesInTx = TableExists(connection, "agent_memories", tx);

                if (versionInTx == 0)
                {
                    if (hasDocsInTx || hasMemoriesInTx)
                    {
                        MigrateLegacyTablesToV2(connection, tx, hasDocsInTx, hasMemoriesInTx);
                        UpgradeSchemaV2ToV3(connection, tx);
                    }
                    else
                    {
                        CreateFreshSchemaV3(connection, tx);
                    }
                }
                else if (versionInTx == 1)
                {
                    UpgradeSchemaV1ToV2(connection, tx);
                    UpgradeSchemaV2ToV3(connection, tx);
                }
                else if (versionInTx == 2)
                {
                    UpgradeSchemaV2ToV3(connection, tx);
                }

                ExecuteNonQuery(connection, tx, $"PRAGMA user_version = {CurrentSchemaVersion};");
            }

            tx.Commit();
        }

        EnsureDeviceIdentityAndModelTag(connection);

        if (string.IsNullOrEmpty(VecExtensionPath))
        {
            VectorEnabled = false;
            return;
        }

        using var vecCmd = connection.CreateCommand();
        vecCmd.CommandText = $"""
            CREATE VIRTUAL TABLE IF NOT EXISTS knowledge_vec USING vec0(
                doc_rowid INTEGER PRIMARY KEY,
                embedding float[{EmbeddingDimensions}] distance_metric=cosine
            );

            CREATE VIRTUAL TABLE IF NOT EXISTS agent_memories_vec USING vec0(
                mem_rowid INTEGER PRIMARY KEY,
                embedding float[{EmbeddingDimensions}] distance_metric=cosine
            );
            """;
        vecCmd.ExecuteNonQuery();
        VectorEnabled = true;
    }

    private void CreatePreMigrationBackupIfNeeded(SqliteConnection sourceConnection, string suffix)
    {
        if (_isMemoryDb || !File.Exists(DbPath))
        {
            return;
        }

        var backupPath = DbPath + suffix;
        if (File.Exists(backupPath))
        {
            return;
        }

        var backupConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        using var backupConnection = new SqliteConnection(backupConnStr);
        backupConnection.Open();
        sourceConnection.BackupDatabase(backupConnection);
    }

    public string? CreateOnlineSnapshot(string suffix)
    {
        if (_isMemoryDb || !File.Exists(DbPath))
        {
            return null;
        }

        var backupPath = DbPath + suffix;
        using var sourceConnection = OpenConnection(loadVec: false);
        var backupConnStr = new SqliteConnectionStringBuilder
        {
            DataSource = backupPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        using var backupConnection = new SqliteConnection(backupConnStr);
        backupConnection.Open();
        sourceConnection.BackupDatabase(backupConnection);
        return backupPath;
    }

    private void EnsureDeviceIdentityAndModelTag(SqliteConnection connection)
    {
        string? deviceId = null;
        using (var cmd = connection.CreateCommand())
        {
            cmd.CommandText = "SELECT value FROM kv_text WHERE key = 'device_id' LIMIT 1;";
            deviceId = cmd.ExecuteScalar() as string;
        }

        if (string.IsNullOrWhiteSpace(deviceId))
        {
            var host = TextFormatting.Slugify(Environment.MachineName, maxLength: 16);
            deviceId = $"{host}-{UlidGenerator.NewUlid()[..8].ToLowerInvariant()}";
            using var ins = connection.CreateCommand();
            ins.CommandText = """
                INSERT OR IGNORE INTO kv_text(key, value) VALUES ('device_id', $dev);
                INSERT OR IGNORE INTO kv_text(key, value) VALUES ('embedding_model', $model);
                """;
            ins.Parameters.AddWithValue("$dev", deviceId);
            ins.Parameters.AddWithValue("$model", DefaultEmbeddingModelTag);
            ins.ExecuteNonQuery();

            using var reread = connection.CreateCommand();
            reread.CommandText = "SELECT value FROM kv_text WHERE key = 'device_id' LIMIT 1;";
            deviceId = reread.ExecuteScalar() as string ?? deviceId;
        }

        DeviceId = deviceId;
        Clock = new HybridLogicalClock(deviceId);
    }

    private static void CreateFreshSchemaV3(SqliteConnection connection, SqliteTransaction tx)
    {
        ExecuteNonQuery(connection, tx, KnowledgeDocsTableSql);
        ExecuteNonQuery(connection, tx, AgentMemoriesTableSql);
        ExecuteNonQuery(connection, tx, AuxiliaryTablesV2Sql);
        ExecuteNonQuery(connection, tx, AuxiliaryTablesV3Sql);
        ExecuteNonQuery(connection, tx, IndexesTriggersAndFtsSql);
    }

    private static void UpgradeSchemaV2ToV3(SqliteConnection connection, SqliteTransaction tx)
    {
        var cols = GetTableColumns(connection, tx, "agent_memories");
        (string Col, string Sql)[] additions =
        [
            ("valid_from", "ALTER TABLE agent_memories ADD COLUMN valid_from TEXT;"),
            ("slot_version", "ALTER TABLE agent_memories ADD COLUMN slot_version INTEGER NOT NULL DEFAULT 1;"),
            ("hlc", "ALTER TABLE agent_memories ADD COLUMN hlc TEXT;"),
            ("device_id", "ALTER TABLE agent_memories ADD COLUMN device_id TEXT;"),
            ("sync_scope", "ALTER TABLE agent_memories ADD COLUMN sync_scope TEXT NOT NULL DEFAULT 'shared';"),
            ("deleted_at", "ALTER TABLE agent_memories ADD COLUMN deleted_at TEXT;"),
            ("parent_hash", "ALTER TABLE agent_memories ADD COLUMN parent_hash TEXT;"),
            ("reuse_count", "ALTER TABLE agent_memories ADD COLUMN reuse_count INTEGER NOT NULL DEFAULT 0;"),
            ("pinned", "ALTER TABLE agent_memories ADD COLUMN pinned INTEGER NOT NULL DEFAULT 0;"),
            ("detail_doc_id", "ALTER TABLE agent_memories ADD COLUMN detail_doc_id TEXT;")
        ];

        foreach (var (col, sql) in additions)
        {
            if (!cols.Contains(col))
            {
                ExecuteNonQuery(connection, tx, sql);
            }
        }

        ExecuteNonQuery(connection, tx, "UPDATE agent_memories SET valid_from = created_at WHERE valid_from IS NULL;");
        ExecuteNonQuery(connection, tx, AuxiliaryTablesV3Sql);
    }

    private static void MigrateLegacyTablesToV2(
        SqliteConnection connection,
        SqliteTransaction tx,
        bool hasDocs,
        bool hasMemories)
    {
        if (hasDocs)
        {
            MigrateKnowledgeDocsTable(connection, tx);
        }
        else
        {
            ExecuteNonQuery(connection, tx, KnowledgeDocsTableSql);
        }

        if (hasMemories)
        {
            MigrateAgentMemoriesTable(connection, tx);
        }
        else
        {
            ExecuteNonQuery(connection, tx, AgentMemoriesTableSql);
        }

        ExecuteNonQuery(connection, tx, AuxiliaryTablesV2Sql);
        ExecuteNonQuery(connection, tx, IndexesTriggersAndFtsSql);
        ExecuteNonQuery(connection, tx, "INSERT INTO knowledge_fts(knowledge_fts) VALUES('rebuild');");
        ExecuteNonQuery(connection, tx, "INSERT INTO knowledge_fts_tok(knowledge_fts_tok) VALUES('rebuild');");
        ExecuteNonQuery(connection, tx, "INSERT INTO agent_memories_fts(agent_memories_fts) VALUES('rebuild');");
        ExecuteNonQuery(connection, tx, "INSERT INTO agent_memories_fts_tok(agent_memories_fts_tok) VALUES('rebuild');");
        BackfillDocLinksAndHashes(connection, tx);
    }

    private static void UpgradeSchemaV1ToV2(SqliteConnection connection, SqliteTransaction tx)
    {
        ExecuteNonQuery(connection, tx, AuxiliaryTablesV2Sql);
        ExecuteNonQuery(connection, tx, IndexesTriggersAndFtsSql);
        ExecuteNonQuery(connection, tx, "INSERT INTO knowledge_fts_tok(knowledge_fts_tok) VALUES('rebuild');");
        ExecuteNonQuery(connection, tx, "INSERT INTO agent_memories_fts_tok(agent_memories_fts_tok) VALUES('rebuild');");
        BackfillDocLinksAndHashes(connection, tx);
    }

    private static void BackfillDocLinksAndHashes(SqliteConnection connection, SqliteTransaction tx)
    {
        var docs = new List<(string Id, string Title, string Tags, string BodyMd)>();
        using (var select = connection.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = "SELECT id, title, tags, body_md FROM knowledge_docs;";
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                docs.Add((
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? string.Empty : reader.GetString(3)));
            }
        }

        if (docs.Count == 0)
        {
            return;
        }

        using var upsertHash = connection.CreateCommand();
        upsertHash.Transaction = tx;
        upsertHash.CommandText = """
            INSERT INTO doc_content_hashes (doc_id, content_hash)
            VALUES ($id, $hash)
            ON CONFLICT(doc_id) DO UPDATE SET content_hash = excluded.content_hash;
            """;
        var pHashId = upsertHash.Parameters.Add("$id", SqliteType.Text);
        var pHashVal = upsertHash.Parameters.Add("$hash", SqliteType.Text);

        using var insertLink = connection.CreateCommand();
        insertLink.Transaction = tx;
        insertLink.CommandText = "INSERT OR IGNORE INTO doc_links (src_id, dst_id) VALUES ($src, $dst);";
        var pSrc = insertLink.Parameters.Add("$src", SqliteType.Text);
        var pDst = insertLink.Parameters.Add("$dst", SqliteType.Text);

        foreach (var (id, title, tags, bodyMd) in docs)
        {
            pHashId.Value = id;
            pHashVal.Value = TextFormatting.ComputeContentHash(title, tags, bodyMd);
            upsertHash.ExecuteNonQuery();

            var links = TextFormatting.ExtractWikiLinks(bodyMd);
            foreach (var dst in links)
            {
                if (string.Equals(id, dst, StringComparison.Ordinal))
                {
                    continue;
                }

                pSrc.Value = id;
                pDst.Value = dst;
                insertLink.ExecuteNonQuery();
            }
        }
    }

    private static void MigrateKnowledgeDocsTable(SqliteConnection connection, SqliteTransaction tx)
    {
        var cols = GetTableColumns(connection, tx, "knowledge_docs");
        var hasEstTokens = cols.Contains("est_tokens");
        var hasHeadingsPreview = cols.Contains("headings_preview");

        ExecuteNonQuery(connection, tx, """
            CREATE TABLE knowledge_docs_new (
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
            """);

        var rows = new List<(long Rid, string Id, string Kind, string Title, string? SourceUrl, string PublishedAt, string CollectedAt, string Summary, string Tags, int EstTokens, string? HeadingsPreview, string BodyMd)>();
        var selectCols = "rowid, id, kind, title, source_url, published_at, collected_at, one_line_summary, tags, body_md"
            + (hasEstTokens ? ", est_tokens" : ", 0")
            + (hasHeadingsPreview ? ", headings_preview" : ", NULL");

        using (var select = connection.CreateCommand())
        {
            select.Transaction = tx;
            select.CommandText = $"SELECT {selectCols} FROM knowledge_docs;";
            using var reader = select.ExecuteReader();
            while (reader.Read())
            {
                var rid = reader.GetInt64(0);
                var bodyMd = reader.IsDBNull(9) ? string.Empty : reader.GetString(9);
                var rawEst = reader.IsDBNull(10) ? 0 : reader.GetInt32(10);
                var rawHeadings = reader.IsDBNull(11) ? null : reader.GetString(11);

                var estTokens = hasEstTokens && rawEst > 0 ? rawEst : TextFormatting.EstimateTokens(bodyMd);
                var headingsPreview = hasHeadingsPreview && rawEst > 0 ? rawHeadings : TextFormatting.BuildHeadingsPreview(bodyMd);

                rows.Add((
                    rid,
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetString(5),
                    reader.GetString(6),
                    reader.GetString(7),
                    reader.GetString(8),
                    estTokens,
                    headingsPreview,
                    bodyMd));
            }
        }

        using (var insert = connection.CreateCommand())
        {
            insert.Transaction = tx;
            insert.CommandText = """
                INSERT INTO knowledge_docs_new (
                    rid, id, kind, title, source_url, published_at, collected_at,
                    one_line_summary, tags, est_tokens, headings_preview, body_md
                )
                VALUES (
                    $rid, $id, $kind, $title, $sourceUrl, $publishedAt, $collectedAt,
                    $summary, $tags, $estTokens, $headingsPreview, $bodyMd
                );
                """;
            var pRid = insert.Parameters.Add("$rid", SqliteType.Integer);
            var pId = insert.Parameters.Add("$id", SqliteType.Text);
            var pKind = insert.Parameters.Add("$kind", SqliteType.Text);
            var pTitle = insert.Parameters.Add("$title", SqliteType.Text);
            var pUrl = insert.Parameters.Add("$sourceUrl", SqliteType.Text);
            var pPub = insert.Parameters.Add("$publishedAt", SqliteType.Text);
            var pCol = insert.Parameters.Add("$collectedAt", SqliteType.Text);
            var pSum = insert.Parameters.Add("$summary", SqliteType.Text);
            var pTags = insert.Parameters.Add("$tags", SqliteType.Text);
            var pEst = insert.Parameters.Add("$estTokens", SqliteType.Integer);
            var pHead = insert.Parameters.Add("$headingsPreview", SqliteType.Text);
            var pBody = insert.Parameters.Add("$bodyMd", SqliteType.Text);

            foreach (var row in rows)
            {
                pRid.Value = row.Rid;
                pId.Value = row.Id;
                pKind.Value = row.Kind;
                pTitle.Value = row.Title;
                pUrl.Value = (object?)row.SourceUrl ?? DBNull.Value;
                pPub.Value = row.PublishedAt;
                pCol.Value = row.CollectedAt;
                pSum.Value = row.Summary;
                pTags.Value = row.Tags;
                pEst.Value = row.EstTokens;
                pHead.Value = (object?)row.HeadingsPreview ?? DBNull.Value;
                pBody.Value = row.BodyMd;
                insert.ExecuteNonQuery();
            }
        }

        ExecuteNonQuery(connection, tx, "DROP TABLE knowledge_docs;");
        ExecuteNonQuery(connection, tx, "ALTER TABLE knowledge_docs_new RENAME TO knowledge_docs;");
    }

    private static void MigrateAgentMemoriesTable(SqliteConnection connection, SqliteTransaction tx)
    {
        var cols = GetTableColumns(connection, tx, "agent_memories");
        var validToExpr = cols.Contains("valid_to") ? "valid_to" : "NULL";
        var supersededByExpr = cols.Contains("superseded_by") ? "superseded_by" : "NULL";
        var relatedFilesExpr = cols.Contains("related_files") ? "related_files" : "NULL";

        ExecuteNonQuery(connection, tx, """
            CREATE TABLE agent_memories_new (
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
            """);

        ExecuteNonQuery(connection, tx, $"""
            INSERT INTO agent_memories_new (
                rid, id, project, category, created_at, updated_at, expires_at,
                valid_to, superseded_by, related_files, fact
            )
            SELECT
                rowid, id, project, category, created_at, updated_at, expires_at,
                {validToExpr}, {supersededByExpr}, {relatedFilesExpr}, fact
            FROM agent_memories;
            """);

        ExecuteNonQuery(connection, tx, "DROP TABLE agent_memories;");
        ExecuteNonQuery(connection, tx, "ALTER TABLE agent_memories_new RENAME TO agent_memories;");
    }

    private static int ReadUserVersion(SqliteConnection connection, SqliteTransaction? tx = null)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "PRAGMA user_version;";
        var scalar = cmd.ExecuteScalar();
        return scalar is null or DBNull ? 0 : Convert.ToInt32(scalar, CultureInfo.InvariantCulture);
    }

    private static bool TableExists(SqliteConnection connection, string tableName, SqliteTransaction? tx = null)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name LIMIT 1;";
        cmd.Parameters.AddWithValue("$name", tableName);
        return cmd.ExecuteScalar() is not null;
    }

    private static HashSet<string> GetTableColumns(SqliteConnection connection, SqliteTransaction tx, string tableName)
    {
        var cols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = $"PRAGMA table_info({tableName});";
        using var reader = cmd.ExecuteReader();
        while (reader.Read())
        {
            cols.Add(reader.GetString(1));
        }

        return cols;
    }

    private static void ExecuteNonQuery(SqliteConnection connection, SqliteTransaction tx, string sql)
    {
        using var cmd = connection.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = sql;
        cmd.ExecuteNonQuery();
    }

    public static string GetNativeVecLibraryFileName()
    {
        if (OperatingSystem.IsWindows())
        {
            return "vec0.dll";
        }

        return OperatingSystem.IsMacOS() ? "vec0.dylib" : "vec0.so";
    }

    private static string? ResolveVecExtensionPath(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath) && File.Exists(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }

        var envPath = Environment.GetEnvironmentVariable("KNOWLEDGE_MCP_VEC_DLL");
        if (!string.IsNullOrWhiteSpace(envPath) && File.Exists(envPath))
        {
            return Path.GetFullPath(envPath);
        }

        var libName = GetNativeVecLibraryFileName();
        var nextToExe = Path.Combine(AppContext.BaseDirectory, libName);
        if (File.Exists(nextToExe))
        {
            return nextToExe;
        }

        var prodPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".knowledge-mcp",
            libName);
        return File.Exists(prodPath) ? prodPath : null;
    }

    public void Dispose()
    {
        lock (_genLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            ReleaseGenConnectionLocked();
        }

        VectorIndex.Dispose();

        _memoryKeepAliveConn?.Dispose();
        _memoryKeepAliveConn = null;

        using var conn = new SqliteConnection(ConnectionString);
        SqliteConnection.ClearPool(conn);
    }

    private sealed class ConnectionInitState
    {
        public bool PragmasApplied;
        public bool VecLoaded;
    }
}
