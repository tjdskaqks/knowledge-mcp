using System.Globalization;
using System.Text;
using Microsoft.Data.Sqlite;

namespace KnowledgeMcp.Storage;

public sealed class KnowledgeRepository(KnowledgeDb db)
{
    private const string IsoUtcFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";

    public static readonly IReadOnlySet<string> ValidKinds = new HashSet<string>(
        ["trend", "hn", "release", "skill", "note"],
        StringComparer.OrdinalIgnoreCase);

    public static string? NormalizeAndValidateKind(string? kind)
    {
        if (string.IsNullOrWhiteSpace(kind))
        {
            return null;
        }

        var normalized = kind.Trim().ToLowerInvariant();
        if (!ValidKinds.Contains(normalized))
        {
            throw new ArgumentException(
                $"Invalid kind '{kind}'. Expected one of: trend, hn, release, skill, note.",
                nameof(kind));
        }

        return normalized;
    }

    public Task UpsertAsync(KnowledgeDocument doc, CancellationToken ct = default)
        => UpsertBatchAsync([doc], ct);

    public async Task<int> UpsertBatchAsync(IEnumerable<KnowledgeDocument> docs, CancellationToken ct = default)
    {
        await using var connection = db.OpenConnection();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        await using var cmd = connection.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = """
            INSERT INTO knowledge_docs (
                id, kind, title, source_url, published_at, one_line_summary, tags, body_md, collected_at
            )
            VALUES (
                $id, $kind, $title, $sourceUrl, $publishedAt, $summary, $tags, $bodyMd, $collectedAt
            )
            ON CONFLICT(id) DO UPDATE SET
                kind = excluded.kind,
                title = excluded.title,
                source_url = excluded.source_url,
                published_at = excluded.published_at,
                one_line_summary = excluded.one_line_summary,
                tags = excluded.tags,
                body_md = excluded.body_md,
                collected_at = excluded.collected_at;
            """;

        var pId = cmd.Parameters.Add("$id", SqliteType.Text);
        var pKind = cmd.Parameters.Add("$kind", SqliteType.Text);
        var pTitle = cmd.Parameters.Add("$title", SqliteType.Text);
        var pSourceUrl = cmd.Parameters.Add("$sourceUrl", SqliteType.Text);
        var pPublishedAt = cmd.Parameters.Add("$publishedAt", SqliteType.Text);
        var pSummary = cmd.Parameters.Add("$summary", SqliteType.Text);
        var pTags = cmd.Parameters.Add("$tags", SqliteType.Text);
        var pBodyMd = cmd.Parameters.Add("$bodyMd", SqliteType.Text);
        var pCollectedAt = cmd.Parameters.Add("$collectedAt", SqliteType.Text);

        var count = 0;
        foreach (var doc in docs)
        {
            pId.Value = doc.Id;
            pKind.Value = doc.Kind;
            pTitle.Value = doc.Title;
            pSourceUrl.Value = (object?)doc.SourceUrl ?? DBNull.Value;
            pPublishedAt.Value = FormatUtc(doc.PublishedAt);
            pSummary.Value = TextFormatting.CollapseWhitespace(doc.OneLineSummary);
            pTags.Value = doc.Tags;
            pBodyMd.Value = doc.BodyMd;
            pCollectedAt.Value = FormatUtc(doc.CollectedAt);

            await cmd.ExecuteNonQueryAsync(ct);
            count++;
        }

        await transaction.CommitAsync(ct);
        return count;
    }

    public async Task<KnowledgeDocument?> GetByIdAsync(string id, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            return null;
        }

        await using var connection = db.OpenConnection();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, kind, title, source_url, published_at, one_line_summary, tags, body_md, collected_at
            FROM knowledge_docs
            WHERE id = $id
            LIMIT 1;
            """;
        cmd.Parameters.AddWithValue("$id", id.Trim());

        await using var reader = await cmd.ExecuteReaderAsync(ct);
        if (!await reader.ReadAsync(ct))
        {
            return null;
        }

        return new KnowledgeDocument(
            Id: reader.GetString(0),
            Kind: reader.GetString(1),
            Title: reader.GetString(2),
            SourceUrl: reader.IsDBNull(3) ? null : reader.GetString(3),
            PublishedAt: ParseUtc(reader.GetString(4)),
            OneLineSummary: reader.GetString(5),
            Tags: reader.GetString(6),
            BodyMd: reader.GetString(7),
            CollectedAt: ParseUtc(reader.GetString(8)));
    }

    public async Task<IReadOnlyList<KnowledgeSummary>> SearchAsync(
        string query,
        string? kind = null,
        int limit = 5,
        CancellationToken ct = default)
    {
        var validatedKind = NormalizeAndValidateKind(kind);
        limit = Math.Clamp(limit, 1, 10);
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var terms = query.Trim()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (terms.Length == 0)
        {
            return [];
        }

        var longTerms = terms.Where(static t => t.Length >= 3).ToArray();
        var shortTerms = terms.Where(static t => t.Length < 3).ToArray();

        await using var connection = db.OpenConnection();
        await using var cmd = connection.CreateCommand();

        if (shortTerms.Length == 0)
        {
            var ftsExpr = BuildFtsPhraseExpression(longTerms);
            var sql = new StringBuilder("""
                SELECT d.id, d.kind, d.title, d.published_at, d.one_line_summary, d.tags
                FROM knowledge_fts f
                JOIN knowledge_docs d ON d.rowid = f.rowid
                WHERE knowledge_fts MATCH $fts
                """);

            cmd.Parameters.AddWithValue("$fts", ftsExpr);
            AppendKindFilter(sql, cmd, validatedKind);
            sql.Append("\nORDER BY bm25(knowledge_fts), d.published_at DESC\nLIMIT $limit;");
            cmd.Parameters.Add("$limit", SqliteType.Integer).Value = limit;
            cmd.CommandText = sql.ToString();
        }
        else
        {
            var sql = new StringBuilder("""
                SELECT d.id, d.kind, d.title, d.published_at, d.one_line_summary, d.tags
                FROM knowledge_docs d
                WHERE 1 = 1
                """);

            if (longTerms.Length > 0)
            {
                sql.Append("\nAND d.rowid IN (SELECT rowid FROM knowledge_fts WHERE knowledge_fts MATCH $fts)");
                cmd.Parameters.AddWithValue("$fts", BuildFtsPhraseExpression(longTerms));
            }

            for (var i = 0; i < shortTerms.Length; i++)
            {
                var paramName = $"$like{i}";
                sql.Append($"""

                    AND (
                        d.title LIKE {paramName} ESCAPE '\'
                        OR d.one_line_summary LIKE {paramName} ESCAPE '\'
                        OR d.tags LIKE {paramName} ESCAPE '\'
                        OR d.body_md LIKE {paramName} ESCAPE '\'
                    )
                    """);
                cmd.Parameters.AddWithValue(paramName, $"%{EscapeLike(shortTerms[i])}%");
            }

            AppendKindFilter(sql, cmd, validatedKind);
            sql.Append("\nORDER BY CASE WHEN d.title LIKE $like0 ESCAPE '\\' THEN 0 ELSE 1 END, d.published_at DESC\nLIMIT $limit;");
            cmd.Parameters.Add("$limit", SqliteType.Integer).Value = limit;
            cmd.CommandText = sql.ToString();
        }

        return await ReadSummariesAsync(cmd, ct);
    }

    public async Task<IReadOnlyList<KnowledgeSummary>> GetRecentAsync(
        string? kind = null,
        int sinceDays = 7,
        int limit = 10,
        CancellationToken ct = default)
    {
        var validatedKind = NormalizeAndValidateKind(kind);
        limit = Math.Clamp(limit, 1, 10);
        sinceDays = Math.Max(1, sinceDays);
        var threshold = FormatUtc(DateTimeOffset.UtcNow.AddDays(-sinceDays));

        await using var connection = db.OpenConnection();
        await using var cmd = connection.CreateCommand();
        var sql = new StringBuilder("""
            SELECT d.id, d.kind, d.title, d.published_at, d.one_line_summary, d.tags
            FROM knowledge_docs d
            WHERE d.published_at >= $since
            """);
        cmd.Parameters.AddWithValue("$since", threshold);
        AppendKindFilter(sql, cmd, validatedKind);
        sql.Append("\nORDER BY d.published_at DESC\nLIMIT $limit;");
        cmd.Parameters.Add("$limit", SqliteType.Integer).Value = limit;
        cmd.CommandText = sql.ToString();

        return await ReadSummariesAsync(cmd, ct);
    }

    public async Task<int> CountAsync(CancellationToken ct = default)
    {
        await using var connection = db.OpenConnection();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM knowledge_docs;";
        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyDictionary<string, int>> CountByKindAsync(CancellationToken ct = default)
    {
        await using var connection = db.OpenConnection();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT kind, COUNT(*) FROM knowledge_docs GROUP BY kind ORDER BY kind;";

        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            counts[reader.GetString(0)] = reader.GetInt32(1);
        }

        return counts;
    }

    internal static string FormatUtc(DateTimeOffset dt)
        => dt.ToUniversalTime().ToString(IsoUtcFormat, CultureInfo.InvariantCulture);

    private static async Task<IReadOnlyList<KnowledgeSummary>> ReadSummariesAsync(SqliteCommand cmd, CancellationToken ct)
    {
        var results = new List<KnowledgeSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var title = reader.GetString(2);
            results.Add(new KnowledgeSummary(
                Id: reader.GetString(0),
                Kind: reader.GetString(1),
                Title: title,
                PublishedAt: reader.GetString(3),
                OneLineSummary: TextFormatting.NormalizeSummary(reader.GetString(4), title),
                Tags: reader.GetString(5)));
        }

        return results;
    }

    private static void AppendKindFilter(StringBuilder sql, SqliteCommand cmd, string? validatedKind)
    {
        if (string.IsNullOrWhiteSpace(validatedKind))
        {
            return;
        }

        sql.Append("\nAND d.kind = $kind");
        cmd.Parameters.AddWithValue("$kind", validatedKind);
    }

    private static string BuildFtsPhraseExpression(string[] terms)
        => string.Join(" ", terms.Select(static t => $"\"{t.Replace("\"", "\"\"")}\""));

    private static string EscapeLike(string value)
        => value
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);

    private static DateTimeOffset ParseUtc(string value)
        => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}
