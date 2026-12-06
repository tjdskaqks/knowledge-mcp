using Microsoft.Data.Sqlite;

namespace KnowledgeMcp.Storage;

public sealed class KnowledgeDb : IDisposable
{
    public string DbPath { get; }
    public string ConnectionString { get; }

    private KnowledgeDb(string dbPath)
    {
        DbPath = Path.GetFullPath(dbPath);
        var dir = Path.GetDirectoryName(DbPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        ConnectionString = new SqliteConnectionStringBuilder
        {
            DataSource = DbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Shared,
            Pooling = true
        }.ToString();
    }

    public static KnowledgeDb Initialize(string dbPath)
    {
        var db = new KnowledgeDb(dbPath);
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
            """;
        cmd.ExecuteNonQuery();
    }

    public void Dispose()
    {
        using var conn = new SqliteConnection(ConnectionString);
        SqliteConnection.ClearPool(conn);
    }
}
