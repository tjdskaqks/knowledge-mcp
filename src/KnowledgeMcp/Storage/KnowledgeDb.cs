using Microsoft.Data.Sqlite;

namespace KnowledgeMcp.Storage;

public sealed class KnowledgeDb : IDisposable
{
    public const int EmbeddingDimensions = 384;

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
        pragma.CommandText = "PRAGMA busy_timeout = 5000;";
        pragma.ExecuteNonQuery();

        if (string.IsNullOrEmpty(VecExtensionPath))
        {
            return connection;
        }

        connection.EnableExtensions();
        connection.LoadExtension(VecExtensionPath);
        return connection;
    }

    private void Migrate()
    {
        using var connection = OpenConnection();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            PRAGMA journal_mode = WAL;
            PRAGMA synchronous = NORMAL;

            CREATE TABLE IF NOT EXISTS knowledge_docs (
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

            CREATE INDEX IF NOT EXISTS idx_knowledge_docs_kind_published
                ON knowledge_docs(kind, published_at DESC);

            CREATE VIRTUAL TABLE IF NOT EXISTS knowledge_fts USING fts5(
                title,
                one_line_summary,
                tags,
                body_md,
                content='knowledge_docs',
                content_rowid='rowid',
                tokenize='trigram'
            );

            CREATE TRIGGER IF NOT EXISTS knowledge_docs_ai AFTER INSERT ON knowledge_docs BEGIN
                INSERT INTO knowledge_fts(rowid, title, one_line_summary, tags, body_md)
                VALUES (new.rowid, new.title, new.one_line_summary, new.tags, new.body_md);
            END;

            CREATE TRIGGER IF NOT EXISTS knowledge_docs_ad AFTER DELETE ON knowledge_docs BEGIN
                INSERT INTO knowledge_fts(knowledge_fts, rowid, title, one_line_summary, tags, body_md)
                VALUES ('delete', old.rowid, old.title, old.one_line_summary, old.tags, old.body_md);
            END;

            CREATE TRIGGER IF NOT EXISTS knowledge_docs_au AFTER UPDATE ON knowledge_docs BEGIN
                INSERT INTO knowledge_fts(knowledge_fts, rowid, title, one_line_summary, tags, body_md)
                VALUES ('delete', old.rowid, old.title, old.one_line_summary, old.tags, old.body_md);
                INSERT INTO knowledge_fts(rowid, title, one_line_summary, tags, body_md)
                VALUES (new.rowid, new.title, new.one_line_summary, new.tags, new.body_md);
            END;

            CREATE TABLE IF NOT EXISTS agent_memories (
                id TEXT PRIMARY KEY,
                project TEXT NOT NULL,
                category TEXT NOT NULL,
                fact TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                expires_at TEXT,
                related_files TEXT
            );

            CREATE INDEX IF NOT EXISTS idx_agent_memories_proj_cat_updated
                ON agent_memories(project, category, updated_at DESC);

            CREATE VIRTUAL TABLE IF NOT EXISTS agent_memories_fts USING fts5(
                project,
                category,
                fact,
                content='agent_memories',
                content_rowid='rowid',
                tokenize='trigram'
            );

            CREATE TRIGGER IF NOT EXISTS agent_memories_ai AFTER INSERT ON agent_memories BEGIN
                INSERT INTO agent_memories_fts(rowid, project, category, fact)
                VALUES (new.rowid, new.project, new.category, new.fact);
            END;

            CREATE TRIGGER IF NOT EXISTS agent_memories_ad AFTER DELETE ON agent_memories BEGIN
                INSERT INTO agent_memories_fts(agent_memories_fts, rowid, project, category, fact)
                VALUES ('delete', old.rowid, old.project, old.category, old.fact);
            END;

            CREATE TRIGGER IF NOT EXISTS agent_memories_au AFTER UPDATE ON agent_memories BEGIN
                INSERT INTO agent_memories_fts(agent_memories_fts, rowid, project, category, fact)
                VALUES ('delete', old.rowid, old.project, old.category, old.fact);
                INSERT INTO agent_memories_fts(rowid, project, category, fact)
                VALUES (new.rowid, new.project, new.category, new.fact);
            END;
            """;
        cmd.ExecuteNonQuery();
        EnsureColumnExists(connection, "agent_memories", "related_files", "TEXT");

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

    private static void EnsureColumnExists(SqliteConnection connection, string table, string column, string definition)
    {
        using var check = connection.CreateCommand();
        check.CommandText = $"PRAGMA table_info({table});";
        using var reader = check.ExecuteReader();
        while (reader.Read())
        {
            if (string.Equals(reader.GetString(1), column, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }

        using var alter = connection.CreateCommand();
        alter.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {definition};";
        alter.ExecuteNonQuery();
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
