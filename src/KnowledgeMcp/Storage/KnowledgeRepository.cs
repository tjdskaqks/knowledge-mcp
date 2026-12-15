using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;

namespace KnowledgeMcp.Storage;

public sealed class KnowledgeRepository(KnowledgeDb db)
{
    private const string IsoUtcFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
    private const double PersonalNoteBoost = 0.0005;
    private const string SummarySelectColumns =
        "d.id, d.kind, d.title, d.published_at, d.one_line_summary, d.tags, d.est_tokens, d.headings_preview";

    public static readonly FrozenSet<string> ValidKinds = new[]
    {
        "trend", "hn", "release", "skill", "note"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public bool VectorEnabled => db.VectorEnabled;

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
                id, kind, title, source_url, published_at, one_line_summary, tags, body_md, collected_at, est_tokens, headings_preview
            )
            VALUES (
                $id, $kind, $title, $sourceUrl, $publishedAt, $summary, $tags, $bodyMd, $collectedAt, $estTokens, $headingsPreview
            )
            ON CONFLICT(id) DO UPDATE SET
                kind = excluded.kind,
                title = excluded.title,
                source_url = excluded.source_url,
                published_at = excluded.published_at,
                one_line_summary = excluded.one_line_summary,
                tags = excluded.tags,
                body_md = excluded.body_md,
                collected_at = excluded.collected_at,
                est_tokens = excluded.est_tokens,
                headings_preview = excluded.headings_preview;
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
        var pEstTokens = cmd.Parameters.Add("$estTokens", SqliteType.Integer);
        var pHeadingsPreview = cmd.Parameters.Add("$headingsPreview", SqliteType.Text);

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
            pEstTokens.Value = TextFormatting.EstimateTokens(doc.BodyMd);
            pHeadingsPreview.Value = (object?)TextFormatting.BuildHeadingsPreview(doc.BodyMd) ?? DBNull.Value;

            await cmd.ExecuteNonQueryAsync(ct);
            count++;
        }

        await transaction.CommitAsync(ct);
        return count;
    }

    public Task UpsertVectorAsync(string docId, ReadOnlyMemory<float> embedding, CancellationToken ct = default)
        => UpsertVectorBatchAsync([(docId, embedding)], ct);

    public async Task<int> UpsertVectorBatchAsync(
        IEnumerable<(string DocId, ReadOnlyMemory<float> Embedding)> items,
        CancellationToken ct = default)
    {
        if (!db.VectorEnabled)
        {
            return 0;
        }

        await using var connection = db.OpenConnection();
        await using var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct);

        await using var lookupCmd = connection.CreateCommand();
        lookupCmd.Transaction = transaction;
        lookupCmd.CommandText = "SELECT rowid FROM knowledge_docs WHERE id = $id LIMIT 1;";
        var pLookupId = lookupCmd.Parameters.Add("$id", SqliteType.Text);

        await using var deleteCmd = connection.CreateCommand();
        deleteCmd.Transaction = transaction;
        deleteCmd.CommandText = "DELETE FROM knowledge_vec WHERE doc_rowid = $rowid;";
        var pDelRowId = deleteCmd.Parameters.Add("$rowid", SqliteType.Integer);

        await using var insertCmd = connection.CreateCommand();
        insertCmd.Transaction = transaction;
        insertCmd.CommandText = "INSERT INTO knowledge_vec(doc_rowid, embedding) VALUES ($rowid, $vec);";
        var pInsRowId = insertCmd.Parameters.Add("$rowid", SqliteType.Integer);
        var pInsVec = insertCmd.Parameters.Add("$vec", SqliteType.Blob);

        var count = 0;
        foreach (var (docId, embedding) in items)
        {
            if (embedding.Length != KnowledgeDb.EmbeddingDimensions)
            {
                throw new ArgumentException(
                    $"Expected embedding length {KnowledgeDb.EmbeddingDimensions}, got {embedding.Length}.",
                    nameof(items));
            }

            pLookupId.Value = docId;
            var scalar = await lookupCmd.ExecuteScalarAsync(ct);
            if (scalar is null or DBNull)
            {
                continue;
            }

            var rowId = Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
            var blob = MemoryMarshal.AsBytes(embedding.Span).ToArray();

            pDelRowId.Value = rowId;
            await deleteCmd.ExecuteNonQueryAsync(ct);

            pInsRowId.Value = rowId;
            pInsVec.Value = blob;
            await insertCmd.ExecuteNonQueryAsync(ct);
            count++;
        }

        if (count > 0)
        {
            await KnowledgeDb.IncrementWriteGenerationAsync(connection, transaction, ct);
        }

        await transaction.CommitAsync(ct);
        return count;
    }

    public async Task<IReadOnlyList<KnowledgeDocument>> GetDocumentsForEmbeddingAsync(
        bool onlyMissing,
        CancellationToken ct = default)
    {
        await using var connection = db.OpenConnection();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = onlyMissing && db.VectorEnabled
            ? """
              SELECT d.id, d.kind, d.title, d.source_url, d.published_at, d.one_line_summary, d.tags, d.body_md, d.collected_at
              FROM knowledge_docs d
              LEFT JOIN knowledge_vec v ON v.doc_rowid = d.rowid
              WHERE v.doc_rowid IS NULL
              ORDER BY d.published_at DESC;
              """
            : """
              SELECT d.id, d.kind, d.title, d.source_url, d.published_at, d.one_line_summary, d.tags, d.body_md, d.collected_at
              FROM knowledge_docs d
              ORDER BY d.published_at DESC;
              """;

        var docs = new List<KnowledgeDocument>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            docs.Add(ReadDocument(reader));
        }

        return docs;
    }

    public async Task<int> VectorCountAsync(CancellationToken ct = default)
    {
        if (!db.VectorEnabled)
        {
            return 0;
        }

        await using var connection = db.OpenConnection();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM knowledge_vec;";
        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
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
        return await reader.ReadAsync(ct) ? ReadDocument(reader) : null;
    }

    public Task<IReadOnlyList<KnowledgeSummary>> SearchAsync(
        string query,
        string? kind = null,
        int limit = 5,
        CancellationToken ct = default)
        => SearchLexicalInternalAsync(query, kind, Math.Clamp(limit, 1, 10), ct);

    public async Task<IReadOnlyList<KnowledgeSummary>> SearchHybridAsync(
        string query,
        ReadOnlyMemory<float>? queryEmbedding,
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

        var candidateCount = Math.Max(limit * 3, 20);
        var lexical = await SearchLexicalInternalAsync(query, validatedKind, candidateCount, ct);

        if (!db.VectorEnabled || queryEmbedding is not { Length: KnowledgeDb.EmbeddingDimensions } vec)
        {
            return lexical.Count <= limit ? lexical : [.. lexical.Take(limit)];
        }

        var semantic = await SearchVectorInternalAsync(vec, validatedKind, candidateCount, ct);
        if (semantic.Count == 0)
        {
            return lexical.Count <= limit ? lexical : [.. lexical.Take(limit)];
        }

        return RankFusion.Fuse(
            lexical,
            semantic,
            static x => x.Id,
            static x => x.PublishedAt,
            limit,
            validatedKind is null
                ? static x => string.Equals(x.Kind, "note", StringComparison.Ordinal) ? PersonalNoteBoost : 0.0
                : null);
    }

    public async Task<IReadOnlyList<KnowledgeSummary>> SearchHybridAsync(
        string query,
        Func<CancellationToken, Task<float[]>>? embedQueryAsync,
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

        var candidateCount = Math.Max(limit * 3, 20);
        var lexicalTask = SearchLexicalInternalAsync(query, validatedKind, candidateCount, ct);
        var embedTask = db.VectorEnabled && embedQueryAsync is not null
            ? embedQueryAsync(ct)
            : null;

        if (embedTask is null)
        {
            var lexicalOnly = await lexicalTask;
            return lexicalOnly.Count <= limit ? lexicalOnly : [.. lexicalOnly.Take(limit)];
        }

        var queryVec = await embedTask;
        var vectorTask = queryVec is { Length: KnowledgeDb.EmbeddingDimensions }
            ? SearchVectorInternalAsync(queryVec, validatedKind, candidateCount, ct)
            : null;

        var lexical = await lexicalTask;
        if (vectorTask is null)
        {
            return lexical.Count <= limit ? lexical : [.. lexical.Take(limit)];
        }

        var semantic = await vectorTask;
        if (semantic.Count == 0)
        {
            return lexical.Count <= limit ? lexical : [.. lexical.Take(limit)];
        }

        return RankFusion.Fuse(
            lexical,
            semantic,
            static x => x.Id,
            static x => x.PublishedAt,
            limit,
            validatedKind is null
                ? static x => string.Equals(x.Kind, "note", StringComparison.Ordinal) ? PersonalNoteBoost : 0.0
                : null);
    }

    public async Task<IReadOnlyList<KnowledgeDocument>> GetAllNotesAsync(CancellationToken ct = default)
    {
        await using var connection = db.OpenConnection();
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, kind, title, source_url, published_at, one_line_summary, tags, body_md, collected_at
            FROM knowledge_docs
            WHERE kind = 'note'
            ORDER BY id ASC;
            """;

        var docs = new List<KnowledgeDocument>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            docs.Add(ReadDocument(reader));
        }

        return docs;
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
        var sql = new StringBuilder($"""
            SELECT {SummarySelectColumns}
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

    private async Task<IReadOnlyList<KnowledgeSummary>> SearchLexicalInternalAsync(
        string query,
        string? kind,
        int limit,
        CancellationToken ct)
    {
        var validatedKind = NormalizeAndValidateKind(kind);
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
            var sql = new StringBuilder($"""
                SELECT {SummarySelectColumns}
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
            var sql = new StringBuilder($"""
                SELECT {SummarySelectColumns}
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

    private async Task<IReadOnlyList<KnowledgeSummary>> SearchVectorInternalAsync(
        ReadOnlyMemory<float> queryEmbedding,
        string? validatedKind,
        int limit,
        CancellationToken ct)
    {
        var fetchK = string.IsNullOrWhiteSpace(validatedKind) ? limit : Math.Max(limit * 4, 40);
        var blob = MemoryMarshal.AsBytes(queryEmbedding.Span).ToArray();

        await using var connection = db.OpenConnection();
        await using var cmd = connection.CreateCommand();
        var sql = new StringBuilder($"""
            SELECT {SummarySelectColumns}
            FROM (
                SELECT doc_rowid, distance
                FROM knowledge_vec
                WHERE embedding MATCH $vec
                  AND k = $k
                ORDER BY distance
            ) v
            JOIN knowledge_docs d ON d.rowid = v.doc_rowid
            WHERE v.distance < 0.85
            """);

        cmd.Parameters.Add("$vec", SqliteType.Blob).Value = blob;
        cmd.Parameters.Add("$k", SqliteType.Integer).Value = fetchK;
        AppendKindFilter(sql, cmd, validatedKind);
        sql.Append("\nORDER BY v.distance ASC\nLIMIT $limit;");
        cmd.Parameters.Add("$limit", SqliteType.Integer).Value = limit;
        cmd.CommandText = sql.ToString();

        return await ReadSummariesAsync(cmd, ct);
    }

    private static KnowledgeDocument ReadDocument(SqliteDataReader reader) => new(
        Id: reader.GetString(0),
        Kind: reader.GetString(1),
        Title: reader.GetString(2),
        SourceUrl: reader.IsDBNull(3) ? null : reader.GetString(3),
        PublishedAt: ParseUtc(reader.GetString(4)),
        OneLineSummary: reader.GetString(5),
        Tags: reader.GetString(6),
        BodyMd: reader.GetString(7),
        CollectedAt: ParseUtc(reader.GetString(8)));

    private static async Task<IReadOnlyList<KnowledgeSummary>> ReadSummariesAsync(SqliteCommand cmd, CancellationToken ct)
    {
        var results = new List<KnowledgeSummary>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var title = reader.GetString(2);
            var estTokens = reader.GetInt32(6);
            var headingsPreview = reader.IsDBNull(7) ? null : reader.GetString(7);

            results.Add(new KnowledgeSummary(
                Id: reader.GetString(0),
                Kind: reader.GetString(1),
                Title: title,
                PublishedAt: reader.GetString(3),
                OneLineSummary: TextFormatting.NormalizeSummary(reader.GetString(4), title),
                Tags: reader.GetString(5),
                EstTokens: estTokens,
                Headings: TextFormatting.ParseHeadingsPreview(headingsPreview)));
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

    internal static string BuildFtsPhraseExpression(string[] terms)
        => string.Join(" ", terms.Select(static t => $"\"{t.Replace("\"", "\"\"")}\""));

    internal static string EscapeLike(string value)
        => value
            .Replace(@"\", @"\\", StringComparison.Ordinal)
            .Replace("%", @"\%", StringComparison.Ordinal)
            .Replace("_", @"\_", StringComparison.Ordinal);

    private static DateTimeOffset ParseUtc(string value)
        => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
}
