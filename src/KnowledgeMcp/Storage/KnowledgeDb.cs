using System.Globalization;
using Microsoft.Data.Sqlite;

namespace KnowledgeMcp.Storage;

public sealed class KnowledgeDb : IDisposable
{
    public const int EmbeddingDimensions = 384;
    public const int CurrentSchemaVersion = 1;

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
            valid_to TEXT,
            superseded_by TEXT,
            related_files TEXT,
            fact TEXT NOT NULL
        );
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

        CREATE TABLE IF NOT EXISTS kv_meta (
            key TEXT PRIMARY KEY,
            value INTEGER NOT NULL
        );

        INSERT OR IGNORE INTO kv_meta(key, value) VALUES ('write_gen', 0);

        CREATE VIRTUAL TABLE IF NOT EXISTS knowledge_fts USING fts5(
            title,
            one_line_summary,
            tags,
            body_md,
            content='knowledge_docs',
            content_rowid='rowid',
            tokenize='trigram'
        );

        DROP TRIGGER IF EXISTS knowledge_docs_ai;
        CREATE TRIGGER knowledge_docs_ai AFTER INSERT ON knowledge_docs BEGIN
            INSERT INTO knowledge_fts(rowid, title, one_line_summary, tags, body_md)
            VALUES (new.rowid, new.title, new.one_line_summary, new.tags, new.body_md);
        END;

        DROP TRIGGER IF EXISTS knowledge_docs_ad;
        CREATE TRIGGER knowledge_docs_ad AFTER DELETE ON knowledge_docs BEGIN
            INSERT INTO knowledge_fts(knowledge_fts, rowid, title, one_line_summary, tags, body_md)
            VALUES ('delete', old.rowid, old.title, old.one_line_summary, old.tags, old.body_md);
        END;

        DROP TRIGGER IF EXISTS knowledge_docs_au;
        CREATE TRIGGER knowledge_docs_au AFTER UPDATE OF title, one_line_summary, tags, body_md ON knowledge_docs BEGIN
            INSERT INTO knowledge_fts(knowledge_fts, rowid, title, one_line_summary, tags, body_md)
            VALUES ('delete', old.rowid, old.title, old.one_line_summary, old.tags, old.body_md);
            INSERT INTO knowledge_fts(rowid, title, one_line_summary, tags, body_md)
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

        DROP TRIGGER IF EXISTS agent_memories_ai;
        CREATE TRIGGER agent_memories_ai AFTER INSERT ON agent_memories BEGIN
            INSERT INTO agent_memories_fts(rowid, project, category, fact)
            VALUES (new.rowid, new.project, new.category, new.fact);
        END;

        DROP TRIGGER IF EXISTS agent_memories_ad;
        CREATE TRIGGER agent_memories_ad AFTER DELETE ON agent_memories BEGIN
            INSERT INTO agent_memories_fts(agent_memories_fts, rowid, project, category, fact)
            VALUES ('delete', old.rowid, old.project, old.category, old.fact);
        END;

        DROP TRIGGER IF EXISTS agent_memories_au;
        CREATE TRIGGER agent_memories_au AFTER UPDATE OF project, category, fact ON agent_memories BEGIN
            INSERT INTO agent_memories_fts(agent_memories_fts, rowid, project, category, fact)
            VALUES ('delete', old.rowid, old.project, old.category, old.fact);
            INSERT INTO agent_memories_fts(rowid, project, category, fact)
            VALUES (new.rowid, new.project, new.category, new.fact);
        END;

        DROP TRIGGER IF EXISTS knowledge_docs_gen_ai;
        CREATE TRIGGER knowledge_docs_gen_ai AFTER INSERT ON knowledge_docs BEGIN
            UPDATE kv_meta SET value = value + 1 WHERE key = 'write_gen';
        END;

        DROP TRIGGER IF EXISTS knowledge_docs_gen_ad;
        CREATE TRIGGER knowledge_docs_gen_ad AFTER DELETE ON knowledge_docs BEGIN
            UPDATE kv_meta SET value = value + 1 WHERE key = 'write_gen';
        END;

        DROP TRIGGER IF EXISTS knowledge_docs_gen_au;
        CREATE TRIGGER knowledge_docs_gen_au AFTER UPDATE ON knowledge_docs BEGIN
            UPDATE kv_meta SET value = value + 1 WHERE key = 'write_gen';
        END;

        DROP TRIGGER IF EXISTS agent_memories_gen_ai;
        CREATE TRIGGER agent_memories_gen_ai AFTER INSERT ON agent_memories BEGIN
            UPDATE kv_meta SET value = value + 1 WHERE key = 'write_gen';
        END;

        DROP TRIGGER IF EXISTS agent_memories_gen_ad;
        CREATE TRIGGER agent_memories_gen_ad AFTER DELETE ON agent_memories BEGIN
            UPDATE kv_meta SET value = value + 1 WHERE key = 'write_gen';
        END;

        DROP TRIGGER IF EXISTS agent_memories_gen_au;
        CREATE TRIGGER agent_memories_gen_au AFTER UPDATE ON agent_memories BEGIN
            UPDATE kv_meta SET value = value + 1 WHERE key = 'write_gen';
        END;
        """;

    public string DbPath { get; }
    public string ConnectionString { get; }
    public string? VecExtensionPath { get; }
    public bool VectorEnabled { get; private set; }

    private KnowledgeDb(string dbPath, string? vecExtensionPath)
    {
        DbPath = Path.GetFullPath(dbPath);
        var dir = Path.GetDirectoryName(DbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        VecExtensionPath = ResolveVecExtensionPath(vecExtensionPath);
        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
    }

    public static KnowledgeDb Initialize(string dbPath, string? vecExtensionPath = null)
    {
        var db = new KnowledgeDb(dbPath, vecExtensionPath);
        db.Migrate();
        return db;
    }

    public SqliteConnection OpenConnection()
    {
        var connection = new SqliteConnection(ConnectionString);
        connection.Open();
        using var pragma = connection.CreateCommand();
        pragma.CommandText = """
            PRAGMA busy_timeout = 5000;
            PRAGMA synchronous = NORMAL;
            PRAGMA cache_size = -16384;
            PRAGMA mmap_size = 268435456;
            PRAGMA temp_store = MEMORY;
            """;
        pragma.ExecuteNonQuery();

        if (string.IsNullOrEmpty(VecExtensionPath))
        {
            return connection;
        }

        connection.EnableExtensions();
        connection.LoadExtension(VecExtensionPath);
        return connection;
    }

    public async Task<long> GetWriteGenerationAsync(CancellationToken ct = default)
    {
        await using var connection = OpenConnection();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT value FROM kv_meta WHERE key = 'write_gen' LIMIT 1;";
        var scalar = await cmd.ExecuteScalarAsync(ct);
        return scalar is null or DBNull ? 0L : Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
    }

    internal static async Task IncrementWriteGenerationAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        CancellationToken ct = default)
    {
        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "UPDATE kv_meta SET value = value + 1 WHERE key = 'write_gen';";
        await cmd.ExecuteNonQueryAsync(ct);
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
                return;
            }
            catch (SqliteException ex) when (ex.SqliteErrorCode is 5 or 6 && attempt < maxAttempts)
            {
                Thread.Sleep(backoffMs);
                backoffMs *= 2;
            }
        }
    }

    private void EnsureOwnerOnlyPermissions()
    {
        if (string.Equals(DbPath, ":memory:", StringComparison.OrdinalIgnoreCase))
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
        if (string.Equals(DbPath, ":memory:", StringComparison.OrdinalIgnoreCase) || File.Exists(DbPath))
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
        using var connection = OpenConnection();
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
                CreatePreMigrationBackupIfNeeded(connection);
            }

            using var tx = connection.BeginTransaction(deferred: false);
            if (ReadUserVersion(connection, tx) < CurrentSchemaVersion)
            {
                var hasDocsInTx = TableExists(connection, "knowledge_docs", tx);
                var hasMemoriesInTx = TableExists(connection, "agent_memories", tx);
                if (hasDocsInTx || hasMemoriesInTx)
                {
                    MigrateLegacyTablesToV1(connection, tx, hasDocsInTx, hasMemoriesInTx);
                }
                else
                {
                    CreateFreshSchemaV1(connection, tx);
                }

                ExecuteNonQuery(connection, tx, $"PRAGMA user_version = {CurrentSchemaVersion};");
            }

            tx.Commit();
        }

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

    private void CreatePreMigrationBackupIfNeeded(SqliteConnection sourceConnection)
    {
        if (string.Equals(DbPath, ":memory:", StringComparison.OrdinalIgnoreCase) || !File.Exists(DbPath))
        {
            return;
        }

        var backupPath = DbPath + ".pre-schema-v1.bak";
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

    private static void CreateFreshSchemaV1(SqliteConnection connection, SqliteTransaction tx)
    {
        ExecuteNonQuery(connection, tx, KnowledgeDocsTableSql);
        ExecuteNonQuery(connection, tx, AgentMemoriesTableSql);
        ExecuteNonQuery(connection, tx, IndexesTriggersAndFtsSql);
    }

    private static void MigrateLegacyTablesToV1(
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

        ExecuteNonQuery(connection, tx, IndexesTriggersAndFtsSql);
        ExecuteNonQuery(connection, tx, "INSERT INTO knowledge_fts(knowledge_fts) VALUES('rebuild');");
        ExecuteNonQuery(connection, tx, "INSERT INTO agent_memories_fts(agent_memories_fts) VALUES('rebuild');");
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
        using var conn = new SqliteConnection(ConnectionString);
        SqliteConnection.ClearPool(conn);
    }
}
