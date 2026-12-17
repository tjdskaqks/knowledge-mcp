using System.Collections.Frozen;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Data.Sqlite;

namespace KnowledgeMcp.Storage;

public sealed class KnowledgeRepository(KnowledgeDb db)
{
    public const int MaxQueryTerms = 32;
    private const string IsoUtcFormat = "yyyy-MM-dd'T'HH:mm:ss.fff'Z'";
    private const double PersonalNoteBoost = 0.0006;
    private const string SummarySelectColumns =
        "d.id, d.kind, d.title, d.published_at, d.one_line_summary, d.tags, d.est_tokens, d.headings_preview";

    public static readonly FrozenSet<string> ValidKinds = new[]
    {
        "trend", "hn", "release", "skill", "note"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    public bool VectorEnabled => db.VectorEnabled;

    internal long GetDocWriteGenerationFast() => db.GetDocWriteGenerationFast();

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
        await using var connection = db.OpenConnection(loadVec: false);
        await using var transaction = connection.BeginTransaction(deferred: false);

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

        await using var hashCmd = connection.CreateCommand();
        hashCmd.Transaction = transaction;
        hashCmd.CommandText = """
            INSERT INTO doc_content_hashes (doc_id, content_hash)
            VALUES ($id, $hash)
            ON CONFLICT(doc_id) DO UPDATE SET content_hash = excluded.content_hash;
            """;
        var pHashId = hashCmd.Parameters.Add("$id", SqliteType.Text);
        var pHashVal = hashCmd.Parameters.Add("$hash", SqliteType.Text);

        await using var delLinksCmd = connection.CreateCommand();
        delLinksCmd.Transaction = transaction;
        delLinksCmd.CommandText = "DELETE FROM doc_links WHERE src_id = $src;";
        var pDelSrc = delLinksCmd.Parameters.Add("$src", SqliteType.Text);

        await using var insLinkCmd = connection.CreateCommand();
        insLinkCmd.Transaction = transaction;
        insLinkCmd.CommandText = "INSERT OR IGNORE INTO doc_links (src_id, dst_id) VALUES ($src, $dst);";
        var pInsSrc = insLinkCmd.Parameters.Add("$src", SqliteType.Text);
        var pInsDst = insLinkCmd.Parameters.Add("$dst", SqliteType.Text);

        var count = 0;
        foreach (var doc in docs)
        {
            var (headings, wikiLinks) = TextFormatting.ExtractHeadingsAndWikiLinks(doc.BodyMd);
            var headingsPreview = headings.Count == 0
                ? null
                : headings.Count <= 6
                    ? string.Join(TextFormatting.HeadingsSeparator, headings)
                    : string.Join(TextFormatting.HeadingsSeparator, headings.Take(6));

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
            pHeadingsPreview.Value = (object?)headingsPreview ?? DBNull.Value;

            await cmd.ExecuteNonQueryAsync(ct);

            pHashId.Value = doc.Id;
            pHashVal.Value = TextFormatting.ComputeContentHash(doc.Title, doc.Tags, doc.BodyMd);
            await hashCmd.ExecuteNonQueryAsync(ct);

            pDelSrc.Value = doc.Id;
            await delLinksCmd.ExecuteNonQueryAsync(ct);

            foreach (var dst in wikiLinks)
            {
                if (string.Equals(doc.Id, dst, StringComparison.Ordinal))
                {
                    continue;
                }

                pInsSrc.Value = doc.Id;
                pInsDst.Value = dst;
                await insLinkCmd.ExecuteNonQueryAsync(ct);
            }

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

        await using var connection = db.OpenConnection(loadVec: true);
        await using var transaction = connection.BeginTransaction(deferred: false);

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

        var blob = new byte[KnowledgeDb.EmbeddingDimensions * sizeof(float)];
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
            MemoryMarshal.AsBytes(embedding.Span).CopyTo(blob);

            pDelRowId.Value = rowId;
            await deleteCmd.ExecuteNonQueryAsync(ct);

            pInsRowId.Value = rowId;
            pInsVec.Value = blob;
            await insertCmd.ExecuteNonQueryAsync(ct);
            count++;
        }

        if (count > 0)
        {
            await KnowledgeDb.IncrementWriteGenerationAsync(connection, transaction, ct, bumpDocs: true, bumpMemories: false);
        }

        await transaction.CommitAsync(ct);
        return count;
    }

    public async Task<IReadOnlyList<KnowledgeDocument>> GetDocumentsForEmbeddingAsync(
        bool onlyMissing,
        CancellationToken ct = default)
    {
        var needsVec = onlyMissing && db.VectorEnabled;
        await using var connection = db.OpenConnection(loadVec: needsVec);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = needsVec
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

        await using var connection = db.OpenConnection(loadVec: true);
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

        await using var connection = db.OpenConnection(loadVec: false);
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

    public async Task<IReadOnlyDictionary<string, KnowledgeDocument>> GetByIdsAsync(
        IReadOnlyList<string> ids,
        CancellationToken ct = default)
    {
        if (ids.Count == 0)
        {
            return new Dictionary<string, KnowledgeDocument>(StringComparer.Ordinal);
        }

        var distinct = new List<string>(ids.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in ids)
        {
            var trimmed = raw?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
            {
                distinct.Add(trimmed);
            }
        }

        if (distinct.Count == 0)
        {
            return new Dictionary<string, KnowledgeDocument>(StringComparer.Ordinal);
        }

        await using var connection = db.OpenConnection(loadVec: false);
        await using var cmd = connection.CreateCommand();
        var sb = new StringBuilder("""
            SELECT id, kind, title, source_url, published_at, one_line_summary, tags, body_md, collected_at
            FROM knowledge_docs
            WHERE id IN (
            """);
        for (var i = 0; i < distinct.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            var pName = $"$id{i}";
            sb.Append(pName);
            cmd.Parameters.AddWithValue(pName, distinct[i]);
        }

        sb.Append(");");
        cmd.CommandText = sb.ToString();

        var results = new Dictionary<string, KnowledgeDocument>(distinct.Count, StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var doc = ReadDocument(reader);
            results[doc.Id] = doc;
        }

        return results;
    }

    public async Task<IReadOnlyList<string>> GetBacklinksAsync(
        string docId,
        int limit = 20,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(docId))
        {
            return [];
        }

        await using var connection = db.OpenConnection(loadVec: false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT src_id
            FROM doc_links
            WHERE dst_id = $id
            ORDER BY src_id ASC
            LIMIT $limit;
            """;
        cmd.Parameters.AddWithValue("$id", docId.Trim());
        cmd.Parameters.Add("$limit", SqliteType.Integer).Value = Math.Clamp(limit, 1, 50);

        var list = new List<string>();
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            list.Add(reader.GetString(0));
        }

        return list;
    }

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string>>> GetBacklinksBatchAsync(
        IReadOnlyList<string> docIds,
        int limitPerDoc = 20,
        CancellationToken ct = default)
    {
        var map = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
        if (docIds.Count == 0)
        {
            return map;
        }

        var distinct = new List<string>(docIds.Count);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in docIds)
        {
            var trimmed = raw?.Trim();
            if (!string.IsNullOrEmpty(trimmed) && seen.Add(trimmed))
            {
                distinct.Add(trimmed);
            }
        }

        if (distinct.Count == 0)
        {
            return map;
        }

        var clampedLimit = Math.Clamp(limitPerDoc, 1, 50);
        await using var connection = db.OpenConnection(loadVec: false);
        await using var cmd = connection.CreateCommand();
        var sb = new StringBuilder("""
            SELECT dst_id, src_id
            FROM doc_links
            WHERE dst_id IN (
            """);
        for (var i = 0; i < distinct.Count; i++)
        {
            if (i > 0)
            {
                sb.Append(", ");
            }

            var pName = $"$id{i}";
            sb.Append(pName);
            cmd.Parameters.AddWithValue(pName, distinct[i]);
        }

        sb.Append(")\nORDER BY dst_id ASC, src_id ASC;");
        cmd.CommandText = sb.ToString();

        var buckets = new Dictionary<string, List<string>>(distinct.Count, StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var dst = reader.GetString(0);
            var src = reader.GetString(1);
            if (!buckets.TryGetValue(dst, out var list))
            {
                list = [];
                buckets[dst] = list;
            }

            if (list.Count < clampedLimit)
            {
                list.Add(src);
            }
        }

        foreach (var kv in buckets)
        {
            map[kv.Key] = kv.Value;
        }

        return map;
    }

    public async Task<Dictionary<string, string>> GetContentHashesAsync(CancellationToken ct = default)
    {
        await using var connection = db.OpenConnection(loadVec: false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT doc_id, content_hash FROM doc_content_hashes;";

        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            map[reader.GetString(0)] = reader.GetString(1);
        }

        return map;
    }

    public async Task<int> DeleteDocumentsByIdsAsync(IEnumerable<string> ids, CancellationToken ct = default)
    {
        var list = ids.Where(static s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal).ToList();
        if (list.Count == 0)
        {
            return 0;
        }

        await using var connection = db.OpenConnection(loadVec: db.VectorEnabled);
        await using var transaction = connection.BeginTransaction(deferred: false);

        await using var delVec = db.VectorEnabled ? connection.CreateCommand() : null;
        SqliteParameter? pVecId = null;
        if (delVec is not null)
        {
            delVec.Transaction = transaction;
            delVec.CommandText = "DELETE FROM knowledge_vec WHERE doc_rowid IN (SELECT rowid FROM knowledge_docs WHERE id = $id);";
            pVecId = delVec.Parameters.Add("$id", SqliteType.Text);
        }

        await using var delDoc = connection.CreateCommand();
        delDoc.Transaction = transaction;
        delDoc.CommandText = "DELETE FROM knowledge_docs WHERE id = $id;";
        var pDocId = delDoc.Parameters.Add("$id", SqliteType.Text);

        var deleted = 0;
        foreach (var id in list)
        {
            if (delVec is not null && pVecId is not null)
            {
                pVecId.Value = id;
                await delVec.ExecuteNonQueryAsync(ct);
            }

            pDocId.Value = id;
            deleted += await delDoc.ExecuteNonQueryAsync(ct);
        }

        await transaction.CommitAsync(ct);
        return deleted;
    }

    public Task<IReadOnlyList<KnowledgeSummary>> SearchAsync(
        string query,
        string? kind = null,
        int limit = 5,
        CancellationToken ct = default)
        => SearchLexicalInternalAsync(query, kind, Math.Clamp(limit, 1, 10), ct);

    public Task<IReadOnlyList<KnowledgeSummary>> SearchHybridAsync(
        string query,
        ReadOnlyMemory<float>? queryEmbedding,
        string? kind = null,
        int limit = 5,
        CancellationToken ct = default)
    {
        Func<CancellationToken, Task<float[]>>? embedFn = queryEmbedding is { Length: KnowledgeDb.EmbeddingDimensions } vec
            ? _ => Task.FromResult(vec.ToArray())
            : null;
        return SearchHybridAsync(query, embedFn, kind, limit, ct);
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
        var preloadTask = db.VectorEnabled && embedQueryAsync is not null
            ? db.VectorIndex.EnsureDocsLoadedAsync(ct)
            : Task.CompletedTask;
        var embedTask = db.VectorEnabled && embedQueryAsync is not null
            ? embedQueryAsync(ct)
            : null;

        if (embedTask is null)
        {
            var lexicalOnly = await lexicalTask;
            return lexicalOnly.Count <= limit ? lexicalOnly : [.. lexicalOnly.Take(limit)];
        }

        var queryVec = await embedTask;
        await preloadTask;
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

    public async Task<IReadOnlyList<KnowledgeSummary>> SearchMultiQueryAsync(
        IReadOnlyList<string> queries,
        Func<string, CancellationToken, Task<float[]>>? embedQueryAsync,
        string? kind = null,
        int limit = 5,
        CancellationToken ct = default)
    {
        var validatedKind = NormalizeAndValidateKind(kind);
        limit = Math.Clamp(limit, 1, 10);

        var cleaned = new List<string>(Math.Min(5, queries.Count));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < queries.Count && cleaned.Count < 5; i++)
        {
            var q = TextFormatting.CollapseWhitespace(queries[i]);
            if (!string.IsNullOrEmpty(q) && seen.Add(q))
            {
                cleaned.Add(q);
            }
        }

        if (cleaned.Count == 0)
        {
            return [];
        }

        if (cleaned.Count == 1)
        {
            return embedQueryAsync is not null && db.VectorEnabled
                ? await SearchHybridAsync(cleaned[0], token => embedQueryAsync(cleaned[0], token), validatedKind, limit, ct)
                : await SearchAsync(cleaned[0], validatedKind, limit, ct);
        }

        if (embedQueryAsync is not null && db.VectorEnabled)
        {
            await db.VectorIndex.EnsureDocsLoadedAsync(ct);
        }

        var perQueryLimit = Math.Min(10, Math.Max(limit, 6));
        var tasks = new Task<IReadOnlyList<KnowledgeSummary>>[cleaned.Count];
        for (var qIdx = 0; qIdx < cleaned.Count; qIdx++)
        {
            var q = cleaned[qIdx];
            tasks[qIdx] = embedQueryAsync is not null && db.VectorEnabled
                ? SearchHybridAsync(q, token => embedQueryAsync(q, token), validatedKind, perQueryLimit, ct)
                : SearchAsync(q, validatedKind, perQueryLimit, ct);
        }

        var rankedLists = await Task.WhenAll(tasks);
        return RankFusion.FuseMany(
            rankedLists,
            static x => x.Id,
            static x => x.PublishedAt,
            limit);
    }

    public async Task<IReadOnlyList<KnowledgeDocument>> GetAllNotesAsync(CancellationToken ct = default)
    {
        await using var connection = db.OpenConnection(loadVec: false);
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

    public async Task<Dictionary<string, NoteSourceMetadata>> GetNoteSourceMetadataAsync(CancellationToken ct = default)
    {
        await using var connection = db.OpenConnection(loadVec: false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = """
            SELECT id, source_url, published_at, tags
            FROM knowledge_docs
            WHERE kind = 'note';
            """;

        var map = new Dictionary<string, NoteSourceMetadata>(StringComparer.Ordinal);
        await using var reader = await cmd.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            var id = reader.GetString(0);
            var sourceUrl = reader.IsDBNull(1) ? null : reader.GetString(1);
            var publishedAt = reader.GetString(2);
            var tags = reader.GetString(3);
            map[id] = new NoteSourceMetadata(sourceUrl, publishedAt, tags);
        }

        return map;
    }

    public async Task<IReadOnlyList<KnowledgeSummary>> GetRecentAsync(
        string? kind = null,
        int sinceDays = 7,
        int limit = 10,
        CancellationToken ct = default)
    {
        var validatedKind = NormalizeAndValidateKind(kind);
        limit = Math.Clamp(limit, 1, 10);
        sinceDays = Math.Clamp(sinceDays, 1, 36_500);
        var threshold = FormatUtc(DateTimeOffset.UtcNow.AddDays(-sinceDays));

        await using var connection = db.OpenConnection(loadVec: false);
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
        await using var connection = db.OpenConnection(loadVec: false);
        await using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM knowledge_docs;";
        var result = await cmd.ExecuteScalarAsync(ct);
        return Convert.ToInt32(result, CultureInfo.InvariantCulture);
    }

    public async Task<IReadOnlyDictionary<string, int>> CountByKindAsync(CancellationToken ct = default)
    {
        await using var connection = db.OpenConnection(loadVec: false);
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

    internal static string[] ParseQueryTerms(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        var sanitized = query.IndexOf('\0') >= 0 ? query.Replace("\0", " ", StringComparison.Ordinal) : query;
        var split = sanitized.Trim()
            .Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (split.Length == 0)
        {
            return [];
        }

        var result = new List<string>(Math.Min(split.Length, MaxQueryTerms));
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var term in split)
        {
            if (seen.Add(term))
            {
                result.Add(term);
                if (result.Count >= MaxQueryTerms)
                {
                    break;
                }
            }
        }

        return [.. result];
    }

    internal static string? BuildTokenizedFtsExpression(string[] terms, bool useOr = false)
    {
        var clauses = new List<string>(terms.Length);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var rawTerm in terms)
        {
            var start = -1;
            for (var i = 0; i <= rawTerm.Length; i++)
            {
                var isTok = i < rawTerm.Length && IsIndexableTokenChar(rawTerm[i]);
                if (isTok)
                {
                    if (start < 0)
                    {
                        start = i;
                    }
                }
                else if (start >= 0)
                {
                    var sub = rawTerm[start..i];
                    start = -1;
                    if (seen.Add(sub))
                    {
                        var escaped = sub.Replace("\"", "\"\"", StringComparison.Ordinal);
                        clauses.Add(sub.Length == 2 && ContainsCjk(sub)
                            ? $"\"{escaped}\"*"
                            : $"\"{escaped}\"");
                        if (clauses.Count >= MaxQueryTerms)
                        {
                            return string.Join(useOr ? " OR " : " ", clauses);
                        }
                    }
                }
            }
        }

        return clauses.Count == 0 ? null : string.Join(useOr ? " OR " : " ", clauses);
    }

    private static bool IsIndexableTokenChar(char ch)
        => char.IsLetterOrDigit(ch) || ch is '#' or '+';

    private static bool ContainsCjk(string term)
    {
        foreach (var ch in term)
        {
            if (ch is (>= '\uAC00' and <= '\uD7A3')
                or (>= '\u3130' and <= '\u318F')
                or (>= '\u4E00' and <= '\u9FFF')
                or (>= '\u3040' and <= '\u30FF'))
            {
                return true;
            }
        }

        return false;
    }

    private async Task<IReadOnlyList<KnowledgeSummary>> SearchLexicalInternalAsync(
        string query,
        string? kind,
        int limit,
        CancellationToken ct)
    {
        var validatedKind = NormalizeAndValidateKind(kind);
        var terms = ParseQueryTerms(query);
        if (terms.Length == 0)
        {
            return [];
        }

        var innerLimit = validatedKind is null ? limit : Math.Max(limit * 6, 60);
        await using var connection = db.OpenConnection(loadVec: false);

        // Stage 1: Fast tokenized Dual-FTS5 (unicode61 tokenchars '#+', prefix='2') strict AND
        var tokAndExpr = BuildTokenizedFtsExpression(terms, useOr: false);
        IReadOnlyList<KnowledgeSummary> results = tokAndExpr is not null
            ? await QueryTokenizedFtsAsync(connection, tokAndExpr, validatedKind, innerLimit, limit, ct)
            : [];

        // Stage 2: Supplement/fallback with trigram FTS5 for >=3-char mid-word compound substrings (e.g. Korean compounds)
        var allLong = terms.All(static t => t.Length >= 3);
        if (results.Count < limit && allLong)
        {
            var trigramHits = await QueryTrigramFtsAsync(connection, BuildFtsPhraseExpression(terms), validatedKind, innerLimit, limit, ct);
            results = RankFusion.MergeUnique(results, trigramHits, static x => x.Id, limit);
        }

        // Stage 3: Relaxed OR fallback when strict AND returns 0 for multi-term queries (qmd#976 / doobidoo#1327)
        if (results.Count == 0 && terms.Length >= 2)
        {
            var tokOrExpr = BuildTokenizedFtsExpression(terms, useOr: true);
            if (tokOrExpr is not null)
            {
                results = await QueryTokenizedFtsAsync(connection, tokOrExpr, validatedKind, innerLimit, limit, ct);
            }
        }

        // Stage 4: Parameterized LIKE fallback only when still empty and single <=2-char or 1-char substring search
        if (results.Count == 0 && (terms.Length == 1 && terms[0].Length <= 2 || terms.Any(static t => t.Length == 1)))
        {
            results = await QueryLikeFallbackAsync(connection, terms, validatedKind, limit, ct);
        }

        return results;
    }

    private static async Task<IReadOnlyList<KnowledgeSummary>> QueryTokenizedFtsAsync(
        SqliteConnection connection,
        string ftsExpr,
        string? validatedKind,
        int innerLimit,
        int limit,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        var sql = new StringBuilder($"""
            SELECT {SummarySelectColumns}
            FROM (
                SELECT rowid, rank
                FROM knowledge_fts_tok
                WHERE knowledge_fts_tok MATCH $fts
                ORDER BY rank
                LIMIT $innerLimit
            ) f
            JOIN knowledge_docs d ON d.rowid = f.rowid
            WHERE 1 = 1
            """);
        cmd.Parameters.AddWithValue("$fts", ftsExpr);
        cmd.Parameters.Add("$innerLimit", SqliteType.Integer).Value = innerLimit;
        AppendKindFilter(sql, cmd, validatedKind);
        sql.Append("\nORDER BY f.rank, d.published_at DESC\nLIMIT $limit;");
        cmd.Parameters.Add("$limit", SqliteType.Integer).Value = limit;
        cmd.CommandText = sql.ToString();

        return await ReadSummariesAsync(cmd, ct);
    }

    private static async Task<IReadOnlyList<KnowledgeSummary>> QueryTrigramFtsAsync(
        SqliteConnection connection,
        string ftsExpr,
        string? validatedKind,
        int innerLimit,
        int limit,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        var sql = new StringBuilder($"""
            SELECT {SummarySelectColumns}
            FROM (
                SELECT rowid, bm25(knowledge_fts) AS rank
                FROM knowledge_fts
                WHERE knowledge_fts MATCH $fts
                ORDER BY rank
                LIMIT $innerLimit
            ) f
            JOIN knowledge_docs d ON d.rowid = f.rowid
            WHERE 1 = 1
            """);
        cmd.Parameters.AddWithValue("$fts", ftsExpr);
        cmd.Parameters.Add("$innerLimit", SqliteType.Integer).Value = innerLimit;
        AppendKindFilter(sql, cmd, validatedKind);
        sql.Append("\nORDER BY f.rank, d.published_at DESC\nLIMIT $limit;");
        cmd.Parameters.Add("$limit", SqliteType.Integer).Value = limit;
        cmd.CommandText = sql.ToString();

        return await ReadSummariesAsync(cmd, ct);
    }

    private static async Task<IReadOnlyList<KnowledgeSummary>> QueryLikeFallbackAsync(
        SqliteConnection connection,
        string[] terms,
        string? validatedKind,
        int limit,
        CancellationToken ct)
    {
        await using var cmd = connection.CreateCommand();
        var sql = new StringBuilder($"""
            SELECT {SummarySelectColumns}
            FROM knowledge_docs d
            WHERE 1 = 1
            """);

        for (var i = 0; i < terms.Length; i++)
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
            cmd.Parameters.AddWithValue(paramName, $"%{EscapeLike(terms[i])}%");
        }

        AppendKindFilter(sql, cmd, validatedKind);
        sql.Append("\nORDER BY CASE WHEN d.title LIKE $like0 ESCAPE '\\' THEN 0 ELSE 1 END, d.published_at DESC\nLIMIT $limit;");
        cmd.Parameters.Add("$limit", SqliteType.Integer).Value = limit;
        cmd.CommandText = sql.ToString();

        return await ReadSummariesAsync(cmd, ct);
    }

    private async Task<IReadOnlyList<KnowledgeSummary>> SearchVectorInternalAsync(
        ReadOnlyMemory<float> queryEmbedding,
        string? validatedKind,
        int limit,
        CancellationToken ct)
    {
        var simd = await db.VectorIndex.SearchDocsAsync(queryEmbedding, validatedKind, limit, ct);
        if (simd is not null)
        {
            return simd;
        }

        var fetchK = string.IsNullOrWhiteSpace(validatedKind) ? limit : Math.Max(limit * 4, 40);
        var blob = MemoryMarshal.AsBytes(queryEmbedding.Span).ToArray();

        await using var connection = db.OpenConnection(loadVec: true);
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
