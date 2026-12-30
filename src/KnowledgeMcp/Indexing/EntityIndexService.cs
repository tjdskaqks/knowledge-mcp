using System.Text.RegularExpressions;
using KnowledgeMcp.Storage;
using Microsoft.Data.Sqlite;

namespace KnowledgeMcp.Indexing;

/// <summary>
/// Derived, rebuildable entity mention index (no graph DB; zero mutation of source rows).
/// Search boost is opt-in via KNOWLEDGE_MCP_ENTITY_BOOST=1 (default OFF until eval proves gain).
/// </summary>
public static partial class EntityIndexService
{
    public static bool IsEntityBoostEnabled()
        => string.Equals(Environment.GetEnvironmentVariable("KNOWLEDGE_MCP_ENTITY_BOOST"), "1", StringComparison.Ordinal);

    [GeneratedRegex(@"`([A-Za-z0-9_./:-]{2,64})`|\b([A-Z][a-z0-9]+(?:[A-Z][a-z0-9]+)+)\b|\b([A-Za-z0-9_-]+\.(?:cs|py|ts|tsx|js|json|md|sql|yml|yaml))\b", RegexOptions.Compiled)]
    private static partial Regex EntityTokenRegex();

    public static IReadOnlyList<string> ExtractEntities(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return [];
        }

        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in EntityTokenRegex().Matches(text))
        {
            var token = m.Groups[1].Success ? m.Groups[1].Value
                : m.Groups[2].Success ? m.Groups[2].Value
                : m.Groups[3].Value;

            token = token.Trim();
            if (token.Length is >= 2 and <= 64)
            {
                set.Add(token.ToLowerInvariant());
                if (set.Count >= 32)
                {
                    break;
                }
            }
        }

        return [.. set];
    }

    public static async Task EnsureTableAsync(SqliteConnection conn, SqliteTransaction? tx = null, CancellationToken ct = default)
    {
        await using var cmd = conn.CreateCommand();
        cmd.Transaction = tx;
        cmd.CommandText = """
            CREATE TABLE IF NOT EXISTS entity_mentions (
                entity TEXT NOT NULL,
                source_type TEXT NOT NULL,
                source_id TEXT NOT NULL,
                PRIMARY KEY (entity, source_type, source_id)
            );
            CREATE INDEX IF NOT EXISTS idx_entity_mentions_entity ON entity_mentions(entity, source_type);
            """;
        await cmd.ExecuteNonQueryAsync(ct);
    }

    public static async Task<int> RebuildAsync(KnowledgeDb db, CancellationToken ct = default)
    {
        await using var conn = db.OpenConnection(loadVec: false);
        using var tx = conn.BeginTransaction(deferred: false);
        await EnsureTableAsync(conn, tx, ct);

        await using (var del = conn.CreateCommand())
        {
            del.Transaction = tx;
            del.CommandText = "DELETE FROM entity_mentions;";
            await del.ExecuteNonQueryAsync(ct);
        }

        var inserted = 0;

        // Index active memories
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = $"SELECT id, fact FROM agent_memories WHERE deleted_at IS NULL AND (valid_to IS NULL OR valid_to = '{KnowledgeDb.MaxValidityTs}');";
            var rows = new List<(string Id, string Text)>();
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                while (await r.ReadAsync(ct))
                {
                    rows.Add((r.GetString(0), r.GetString(1)));
                }
            }

            foreach (var (id, text) in rows)
            {
                foreach (var entity in ExtractEntities(text))
                {
                    inserted += await InsertMentionAsync(conn, tx, entity, "memory", id, ct);
                }
            }
        }

        // Index docs
        await using (var cmd = conn.CreateCommand())
        {
            cmd.Transaction = tx;
            cmd.CommandText = "SELECT id, title, one_line_summary FROM knowledge_docs;";
            var rows = new List<(string Id, string Text)>();
            await using (var r = await cmd.ExecuteReaderAsync(ct))
            {
                while (await r.ReadAsync(ct))
                {
                    rows.Add((r.GetString(0), r.GetString(1) + " " + (r.IsDBNull(2) ? "" : r.GetString(2))));
                }
            }

            foreach (var (id, text) in rows)
            {
                foreach (var entity in ExtractEntities(text))
                {
                    inserted += await InsertMentionAsync(conn, tx, entity, "doc", id, ct);
                }
            }
        }

        tx.Commit();
        return inserted;
    }

    private static async Task<int> InsertMentionAsync(
        SqliteConnection conn,
        SqliteTransaction tx,
        string entity,
        string sourceType,
        string sourceId,
        CancellationToken ct)
    {
        await using var ins = conn.CreateCommand();
        ins.Transaction = tx;
        ins.CommandText = "INSERT OR IGNORE INTO entity_mentions (entity, source_type, source_id) VALUES ($e, $t, $id);";
        ins.Parameters.AddWithValue("$e", entity);
        ins.Parameters.AddWithValue("$t", sourceType);
        ins.Parameters.AddWithValue("$id", sourceId);
        return await ins.ExecuteNonQueryAsync(ct);
    }
}
