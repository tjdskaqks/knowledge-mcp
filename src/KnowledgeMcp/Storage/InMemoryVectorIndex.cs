using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using KnowledgeMcp.Diagnostics;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Security;

namespace KnowledgeMcp.Storage;

internal sealed class InMemoryVectorIndex(KnowledgeDb db) : IDisposable
{
    public const int MaxInMemoryVectors = 25_000;
    private const float MaxCosineDistance = 0.85f;
    private const float MinCosineSimilarity = 1f - MaxCosineDistance;

    private readonly SemaphoreSlim _docLoadLock = new(1, 1);
    private readonly SemaphoreSlim _memLoadLock = new(1, 1);
    private readonly bool _ramPermitsInMemory = CheckRamBudget();

    private DocSnapshot? _docSnapshot;
    private MemorySnapshot? _memSnapshot;
    private bool _docOverflowed;
    private bool _memOverflowed;
    private bool _disposed;

    public string Mode
    {
        get
        {
            if (!db.VectorEnabled)
            {
                return "fts5-only";
            }

            return _ramPermitsInMemory && !_docOverflowed && !_memOverflowed
                ? "in-memory-simd"
                : "sqlite-vec";
        }
    }

    public int LoadedDocVectorCount => Volatile.Read(ref _docSnapshot)?.Count ?? 0;
    public int LoadedMemoryVectorCount => Volatile.Read(ref _memSnapshot)?.Count ?? 0;

    public async Task WarmupAsync(CancellationToken ct = default)
    {
        if (!db.VectorEnabled || !_ramPermitsInMemory)
        {
            return;
        }

        await Task.WhenAll(
            EnsureDocsLoadedAsync(ct),
            EnsureMemoriesLoadedAsync(ct));
    }

    public Task EnsureDocsLoadedAsync(CancellationToken ct = default)
        => GetOrReloadDocsSnapshotAsync(ct);

    public Task EnsureMemoriesLoadedAsync(CancellationToken ct = default)
        => GetOrReloadMemorySnapshotAsync(ct);

    public async Task<IReadOnlyList<KnowledgeSummary>?> SearchDocsAsync(
        ReadOnlyMemory<float> queryEmbedding,
        string? validatedKind,
        int limit,
        CancellationToken ct = default)
    {
        if (!db.VectorEnabled || !_ramPermitsInMemory || limit <= 0)
        {
            return null;
        }

        var snapshot = await GetOrReloadDocsSnapshotAsync(ct);
        if (snapshot is null)
        {
            return null;
        }

        if (snapshot.Count == 0 || queryEmbedding.Length != KnowledgeDb.EmbeddingDimensions)
        {
            return [];
        }

        Span<float> normQuery = stackalloc float[KnowledgeDb.EmbeddingDimensions];
        if (!TryNormalize(queryEmbedding.Span, normQuery))
        {
            return [];
        }

        var filterKindId = validatedKind is null ? (byte)0 : MapKindId(validatedKind);
        var topK = new TopKBuffer(Math.Min(limit, snapshot.Count));
        var flat = snapshot.FlatVectors;
        var kindIds = snapshot.KindIds;
        const int dims = KnowledgeDb.EmbeddingDimensions;

        for (var i = 0; i < snapshot.Count; i++)
        {
            if (filterKindId != 0 && kindIds[i] != filterKindId)
            {
                continue;
            }

            var dot = TensorPrimitives.Dot(normQuery, flat.AsSpan(i * dims, dims));
            if (dot > MinCosineSimilarity)
            {
                topK.TryInsert(i, dot);
            }
        }

        if (topK.Count == 0)
        {
            return [];
        }

        var results = new KnowledgeSummary[topK.Count];
        for (var i = 0; i < topK.Count; i++)
        {
            results[i] = snapshot.Summaries[topK.GetIndex(i)];
        }

        return results;
    }

    public async Task<IReadOnlyList<MemoryItem>?> SearchMemoriesAsync(
        ReadOnlyMemory<float> queryEmbedding,
        string? scopeProject,
        string? category,
        string? file,
        string? dateStart,
        string? dateEnd,
        string nowStr,
        int limit,
        CancellationToken ct = default)
    {
        if (!db.VectorEnabled || !_ramPermitsInMemory || limit <= 0)
        {
            return null;
        }

        var snapshot = await GetOrReloadMemorySnapshotAsync(ct);
        if (snapshot is null)
        {
            return null;
        }

        if (snapshot.Count == 0 || queryEmbedding.Length != KnowledgeDb.EmbeddingDimensions)
        {
            return [];
        }

        Span<float> normQuery = stackalloc float[KnowledgeDb.EmbeddingDimensions];
        if (!TryNormalize(queryEmbedding.Span, normQuery))
        {
            return [];
        }

        var hasProject = !string.IsNullOrWhiteSpace(scopeProject);
        var isGlobalOnly = string.Equals(scopeProject, "global", StringComparison.Ordinal);
        var hasCategory = !string.IsNullOrWhiteSpace(category);
        var lowerFile = string.IsNullOrWhiteSpace(file) ? null : file.Trim().Replace('\\', '/').ToLowerInvariant();
        var hasStart = !string.IsNullOrWhiteSpace(dateStart);
        var hasEnd = !string.IsNullOrWhiteSpace(dateEnd);

        var topK = new TopKBuffer(Math.Min(limit, snapshot.Count));
        var flat = snapshot.FlatVectors;
        var items = snapshot.Items;
        var lowerFiles = snapshot.LowerRelatedFiles;
        const int dims = KnowledgeDb.EmbeddingDimensions;

        for (var i = 0; i < snapshot.Count; i++)
        {
            var item = items[i];
            if (item.ExpiresAt is not null && string.CompareOrdinal(item.ExpiresAt, nowStr) <= 0)
            {
                continue;
            }

            if (hasProject)
            {
                if (isGlobalOnly)
                {
                    if (!string.Equals(item.Project, "global", StringComparison.Ordinal))
                    {
                        continue;
                    }
                }
                else if (!string.Equals(item.Project, scopeProject, StringComparison.Ordinal)
                    && !string.Equals(item.Project, "global", StringComparison.Ordinal))
                {
                    continue;
                }
            }

            if (hasCategory && !string.Equals(item.Category, category, StringComparison.Ordinal))
            {
                continue;
            }

            if (lowerFile is not null && !MatchesNormalizedFile(lowerFiles[i], lowerFile))
            {
                continue;
            }

            if (hasStart && string.CompareOrdinal(item.UpdatedAt, dateStart) < 0)
            {
                continue;
            }

            if (hasEnd && string.CompareOrdinal(item.UpdatedAt, dateEnd) > 0)
            {
                continue;
            }

            var dot = TensorPrimitives.Dot(normQuery, flat.AsSpan(i * dims, dims));
            if (dot > MinCosineSimilarity)
            {
                topK.TryInsert(i, dot);
            }
        }

        if (topK.Count == 0)
        {
            return [];
        }

        var results = new MemoryItem[topK.Count];
        for (var i = 0; i < topK.Count; i++)
        {
            results[i] = items[topK.GetIndex(i)];
        }

        return MemoryRepository.RefreshStaleFlags(results);
    }

    private async Task<DocSnapshot?> GetOrReloadDocsSnapshotAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed))
        {
            return null;
        }

        var currentGen = db.GetDocWriteGenerationFast();
        var existing = Volatile.Read(ref _docSnapshot);
        if (existing is not null && existing.WriteGen == currentGen)
        {
            return existing;
        }

        try
        {
            await _docLoadLock.WaitAsync(ct);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        try
        {
            if (Volatile.Read(ref _disposed))
            {
                return null;
            }

            currentGen = db.GetDocWriteGenerationFast();
            existing = Volatile.Read(ref _docSnapshot);
            if (existing is not null && existing.WriteGen == currentGen)
            {
                return existing;
            }

            await using var conn = db.OpenConnection(loadVec: true);
            using var tx = conn.BeginTransaction();

            int total;
            await using (var countCmd = conn.CreateCommand())
            {
                countCmd.Transaction = tx;
                countCmd.CommandText = "SELECT COUNT(*) FROM knowledge_vec;";
                total = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));
            }

            if (total > MaxInMemoryVectors)
            {
                _docOverflowed = true;
                Volatile.Write(ref _docSnapshot, null);
                return null;
            }

            _docOverflowed = false;
            if (total == 0)
            {
                var empty = new DocSnapshot(currentGen, 0, [], [], []);
                Volatile.Write(ref _docSnapshot, empty);
                return empty;
            }

            var flat = new float[total * KnowledgeDb.EmbeddingDimensions];
            var summaries = new KnowledgeSummary[total];
            var kindIds = new byte[total];
            var idx = 0;

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT v.embedding, d.id, d.kind, d.title, d.published_at, d.one_line_summary, d.tags, d.est_tokens, d.headings_preview
                FROM knowledge_vec v
                JOIN knowledge_docs d ON d.rowid = v.doc_rowid;
                """;

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct) && idx < total)
            {
                var blob = reader.GetFieldValue<byte[]>(0);
                if (blob.Length != KnowledgeDb.EmbeddingDimensions * sizeof(float))
                {
                    continue;
                }

                var srcFloats = MemoryMarshal.Cast<byte, float>(blob.AsSpan());
                var dstSpan = flat.AsSpan(idx * KnowledgeDb.EmbeddingDimensions, KnowledgeDb.EmbeddingDimensions);
                if (!TryNormalize(srcFloats, dstSpan))
                {
                    continue;
                }

                var kind = reader.GetString(2);
                var title = reader.GetString(3);
                var headingsPreview = reader.IsDBNull(8) ? null : reader.GetString(8);

                summaries[idx] = new KnowledgeSummary(
                    Id: reader.GetString(1),
                    Kind: kind,
                    Title: title,
                    PublishedAt: reader.GetString(4),
                    OneLineSummary: TextFormatting.NormalizeSummary(reader.GetString(5), title),
                    Tags: reader.GetString(6),
                    EstTokens: reader.GetInt32(7),
                    Headings: TextFormatting.ParseHeadingsPreview(headingsPreview));
                kindIds[idx] = MapKindId(kind);
                idx++;
            }

            var loaded = new DocSnapshot(currentGen, idx, flat, summaries, kindIds);
            Volatile.Write(ref _docSnapshot, loaded);
            return loaded;
        }
        finally
        {
            if (!Volatile.Read(ref _disposed))
            {
                try
                {
                    _docLoadLock.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Ignore concurrent dispose race.
                }
            }
        }
    }

    private async Task<MemorySnapshot?> GetOrReloadMemorySnapshotAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed))
        {
            return null;
        }

        var currentGen = db.GetMemWriteGenerationFast();
        var existing = Volatile.Read(ref _memSnapshot);
        if (existing is not null && existing.WriteGen == currentGen)
        {
            return existing;
        }

        try
        {
            await _memLoadLock.WaitAsync(ct);
        }
        catch (ObjectDisposedException)
        {
            return null;
        }

        try
        {
            if (Volatile.Read(ref _disposed))
            {
                return null;
            }

            currentGen = db.GetMemWriteGenerationFast();
            existing = Volatile.Read(ref _memSnapshot);
            if (existing is not null && existing.WriteGen == currentGen)
            {
                return existing;
            }

            await using var conn = db.OpenConnection(loadVec: true);
            using var tx = conn.BeginTransaction();

            int total;
            await using (var countCmd = conn.CreateCommand())
            {
                countCmd.Transaction = tx;
                countCmd.CommandText = "SELECT COUNT(*) FROM agent_memories_vec;";
                total = Convert.ToInt32(await countCmd.ExecuteScalarAsync(ct));
            }

            if (total > MaxInMemoryVectors)
            {
                _memOverflowed = true;
                Volatile.Write(ref _memSnapshot, null);
                return null;
            }

            _memOverflowed = false;
            if (total == 0)
            {
                var empty = new MemorySnapshot(currentGen, 0, [], [], []);
                Volatile.Write(ref _memSnapshot, empty);
                return empty;
            }

            var flat = new float[total * KnowledgeDb.EmbeddingDimensions];
            var items = new MemoryItem[total];
            var lowerFiles = new string[total];
            var idx = 0;

            await using var cmd = conn.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = """
                SELECT v.embedding, m.id, m.project, m.category, m.fact, m.updated_at, m.expires_at, m.related_files, m.valid_to, m.superseded_by
                FROM agent_memories_vec v
                JOIN agent_memories m ON m.rowid = v.mem_rowid
                WHERE m.valid_to IS NULL;
                """;

            await using var reader = await cmd.ExecuteReaderAsync(ct);
            while (await reader.ReadAsync(ct) && idx < total)
            {
                var blob = reader.GetFieldValue<byte[]>(0);
                if (blob.Length != KnowledgeDb.EmbeddingDimensions * sizeof(float))
                {
                    continue;
                }

                var srcFloats = MemoryMarshal.Cast<byte, float>(blob.AsSpan());
                var dstSpan = flat.AsSpan(idx * KnowledgeDb.EmbeddingDimensions, KnowledgeDb.EmbeddingDimensions);
                if (!TryNormalize(srcFloats, dstSpan))
                {
                    continue;
                }

                var id = reader.GetString(1);
                var rawFact = reader.GetString(4);
                var updatedAt = reader.GetString(5);
                var relatedFiles = reader.IsDBNull(7) ? null : reader.GetString(7);

                items[idx] = new MemoryItem(
                    Id: id,
                    Project: reader.GetString(2),
                    Category: reader.GetString(3),
                    Fact: ContentSecurityGuard.SanitizeMemoryFactForRead(id, rawFact),
                    UpdatedAt: updatedAt,
                    ExpiresAt: reader.IsDBNull(6) ? null : reader.GetString(6),
                    RelatedFiles: relatedFiles,
                    IsStale: null,
                    ValidTo: reader.IsDBNull(8) ? null : reader.GetString(8),
                    SupersededBy: reader.IsDBNull(9) ? null : reader.GetString(9));
                lowerFiles[idx] = relatedFiles is null ? string.Empty : relatedFiles.Replace('\\', '/').ToLowerInvariant();
                idx++;
            }

            var loaded = new MemorySnapshot(currentGen, idx, flat, items, lowerFiles);
            Volatile.Write(ref _memSnapshot, loaded);
            return loaded;
        }
        finally
        {
            if (!Volatile.Read(ref _disposed))
            {
                try
                {
                    _memLoadLock.Release();
                }
                catch (ObjectDisposedException)
                {
                    // Ignore concurrent dispose race.
                }
            }
        }
    }

    internal static bool MatchesNormalizedFile(string normalizedRelatedFiles, string normalizedFilter)
    {
        if (string.IsNullOrEmpty(normalizedRelatedFiles) || string.IsNullOrEmpty(normalizedFilter))
        {
            return false;
        }

        foreach (var rawPart in normalizedRelatedFiles.Split([',', ';', '\n', '\r'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (string.Equals(rawPart, normalizedFilter, StringComparison.Ordinal)
                || rawPart.EndsWith("/" + normalizedFilter, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static bool TryNormalize(ReadOnlySpan<float> source, Span<float> destination)
    {
        var norm = TensorPrimitives.Norm(source);
        if (norm <= 1e-12f || float.IsNaN(norm) || float.IsInfinity(norm))
        {
            return false;
        }

        if (MathF.Abs(norm - 1f) <= 1e-4f)
        {
            source.CopyTo(destination);
        }
        else
        {
            TensorPrimitives.Divide(source, norm, destination);
        }

        return true;
    }

    private static byte MapKindId(string kind) => kind switch
    {
        "trend" => 1,
        "hn" => 2,
        "release" => 3,
        "skill" => 4,
        "note" => 5,
        _ => 0
    };

    private static bool CheckRamBudget()
    {
        try
        {
            var avail = HardwareProbe.Detect().AvailableRamMb;
            return avail == 0 || avail >= 1024;
        }
        catch
        {
            return true;
        }
    }

    public void Dispose()
    {
        if (Volatile.Read(ref _disposed))
        {
            return;
        }

        Volatile.Write(ref _disposed, true);
        Volatile.Write(ref _docSnapshot, null);
        Volatile.Write(ref _memSnapshot, null);
        _docLoadLock.Dispose();
        _memLoadLock.Dispose();
    }

    private sealed record DocSnapshot(
        long WriteGen,
        int Count,
        float[] FlatVectors,
        KnowledgeSummary[] Summaries,
        byte[] KindIds);

    private sealed record MemorySnapshot(
        long WriteGen,
        int Count,
        float[] FlatVectors,
        MemoryItem[] Items,
        string[] LowerRelatedFiles);

    private struct TopKBuffer(int capacity)
    {
        private readonly int[] _indices = new int[capacity];
        private readonly float[] _scores = new float[capacity];
        private int _count;

        public readonly int Count => _count;
        public readonly int GetIndex(int rank) => _indices[rank];

        public void TryInsert(int index, float score)
        {
            if (_count == capacity && score <= _scores[_count - 1])
            {
                return;
            }

            var pos = _count < capacity ? _count++ : capacity - 1;
            while (pos > 0 && score > _scores[pos - 1])
            {
                _scores[pos] = _scores[pos - 1];
                _indices[pos] = _indices[pos - 1];
                pos--;
            }

            _scores[pos] = score;
            _indices[pos] = index;
        }
    }
}
