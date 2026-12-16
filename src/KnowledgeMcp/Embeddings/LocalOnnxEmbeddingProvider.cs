using System.Numerics.Tensors;
using System.Runtime.InteropServices;
using KnowledgeMcp.Diagnostics;
using KnowledgeMcp.Storage;
using Microsoft.Data.Sqlite;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.Tokenizers;

namespace KnowledgeMcp.Embeddings;

public sealed class LocalOnnxEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    private const int MaxSequenceLength = 512;
    private const int QueryCacheCapacity = 256;
    private const int PersistentQueryCacheCapacity = 2048;
    private const long XlmrBosId = 0;
    private const long XlmrEosId = 2;
    private const long XlmrUnkId = 3;

    private static readonly long[] AllOnes512 = [.. Enumerable.Repeat(1L, MaxSequenceLength)];
    private static readonly long[] AllZeros512 = new long[MaxSequenceLength];

    [ThreadStatic]
    private static long[]? _reusableInputIds;

    [ThreadStatic]
    private static float[]? _reusablePooled;

    private readonly string _modelPath;
    private readonly string _tokenizerPath;
    private readonly string? _queryCachePath;
    private readonly string _modelSignature;
    private readonly Lock _initLock = new();
    private readonly Lock _cacheLock = new();
    private readonly Lock _diskCacheLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, float[] Vector)>> _queryCacheMap = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, float[] Vector)> _queryCacheLru = new();

    private InferenceSession? _session;
    private RunOptions? _runOptions;
    private string[]? _inputNames;
    private string[]? _outputNames;
    private SentencePieceTokenizer? _tokenizer;
    private bool _hasTokenTypeIds;
    private bool _initialized;
    private bool _disposed;
    private long _inferenceCallCount;
    private OnnxTuningRecommendation? _cachedTuning;
    private PersistentQueryVectorCache? _diskCache;

    public LocalOnnxEmbeddingProvider(string modelDirectory, string? queryCachePath = null)
    {
        var fullDir = Path.GetFullPath(modelDirectory);
        _modelPath = Path.Combine(fullDir, "model_quantized.onnx");
        _tokenizerPath = Path.Combine(fullDir, "sentencepiece.bpe.model");
        _queryCachePath = string.IsNullOrWhiteSpace(queryCachePath) ? null : Path.GetFullPath(queryCachePath);
        _modelSignature = ComputeModelSignature(_modelPath);
    }

    public int Dimensions => KnowledgeDb.EmbeddingDimensions;

    internal long InferenceCallCount => Volatile.Read(ref _inferenceCallCount);

    internal int PersistentQueryCacheCount()
    {
        if (_queryCachePath is null)
        {
            return 0;
        }

        lock (_diskCacheLock)
        {
            if (_disposed)
            {
                return 0;
            }

            return EnsureDiskCacheLocked()?.Count(_modelSignature) ?? 0;
        }
    }

    public static string ResolveDefaultModelDirectory()
    {
        var envDir = Environment.GetEnvironmentVariable("KNOWLEDGE_MCP_MODEL_DIR");
        if (!string.IsNullOrWhiteSpace(envDir))
        {
            return envDir;
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".knowledge-mcp",
            "models",
            "multilingual-e5-small");
    }

    public static bool IsModelAvailable(string modelDirectory)
        => File.Exists(Path.Combine(modelDirectory, "model_quantized.onnx"))
            && File.Exists(Path.Combine(modelDirectory, "sentencepiece.bpe.model"));

    public Task WarmupAsync(CancellationToken ct = default)
        => Task.Run(() =>
        {
            EnsureInitialized();
            _ = EmbedCoreSingle("query: warmup");
        }, ct);

    public Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default)
    {
        var cacheKey = TextFormatting.CollapseWhitespace(text);
        if (TryGetCachedQuery(cacheKey, out var cached))
        {
            return Task.FromResult(cached);
        }

        // Fast cross-process sidecar hit: bypasses 1.2s ONNX initialization completely!
        if (TryGetDiskCachedQuery(cacheKey, out var diskCached))
        {
            StoreCachedQuery(cacheKey, (float[])diskCached.Clone());
            return Task.FromResult(diskCached);
        }

        return Task.Run(() =>
        {
            if (TryGetCachedQuery(cacheKey, out var hit))
            {
                return hit;
            }

            if (TryGetDiskCachedQuery(cacheKey, out var diskHit))
            {
                StoreCachedQuery(cacheKey, (float[])diskHit.Clone());
                return diskHit;
            }

            var vector = EmbedCoreSingle($"query: {cacheKey}");
            StoreCachedQuery(cacheKey, (float[])vector.Clone());
            StoreDiskCachedQuery(cacheKey, vector);
            return vector;
        }, ct);
    }

    public Task<float[]> EmbedPassageAsync(string text, CancellationToken ct = default)
        => Task.Run(() => EmbedCoreSingle($"passage: {text}"), ct);

    public Task<IReadOnlyList<float[]>> EmbedPassagesAsync(
        IReadOnlyList<string> texts,
        int batchSize = 16,
        CancellationToken ct = default)
    {
        if (texts.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<float[]>>([]);
        }

        var tuning = GetOnnxTuning();
        var cores = Math.Max(1, Environment.ProcessorCount);
        var maxNonOversubscribed = Math.Max(1, cores / Math.Max(1, tuning.IntraOpNumThreads));
        var maxParallelism = Math.Clamp(Math.Min(tuning.BatchMaxParallelism, maxNonOversubscribed), 1, Math.Max(1, Math.Min(batchSize, 4)));

        return Task.Run<IReadOnlyList<float[]>>(() =>
        {
            EnsureInitialized();
            var allResults = new float[texts.Count][];

            if (maxParallelism <= 1 || texts.Count < 4)
            {
                for (var i = 0; i < texts.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    allResults[i] = EmbedCoreSingle($"passage: {texts[i]}");
                }

                return allResults;
            }

            // INT8 DynamicQuantizeLinear ONNX models drift (~0.003 cosine) when variable-length
            // sequences are padded into one tensor. Running unpadded sequences concurrently across
            // the thread-safe InferenceSession preserves exact cosine=1.0 and avoids O(L^2) pad waste.
            Parallel.For(
                0,
                texts.Count,
                new ParallelOptions
                {
                    MaxDegreeOfParallelism = maxParallelism,
                    CancellationToken = ct
                },
                i => allResults[i] = EmbedCoreSingle($"passage: {texts[i]}"));

            return allResults;
        }, ct);
    }

    public static string BuildDocumentEmbeddingText(KnowledgeDocument doc)
    {
        var bodyPreview = doc.BodyMd.Length <= 1500 ? doc.BodyMd : doc.BodyMd[..1500];
        return $"{doc.Title}\n{doc.OneLineSummary}\n{doc.Tags}\n{bodyPreview}";
    }

    public static string BuildMemoryEmbeddingText(string project, string category, string fact)
        => $"[{project}/{category}] {fact}";

    private bool TryGetCachedQuery(string key, out float[] vector)
    {
        lock (_cacheLock)
        {
            if (_queryCacheMap.TryGetValue(key, out var node))
            {
                if (!ReferenceEquals(node, _queryCacheLru.First))
                {
                    _queryCacheLru.Remove(node);
                    _queryCacheLru.AddFirst(node);
                }

                vector = (float[])node.Value.Vector.Clone();
                return true;
            }
        }

        vector = [];
        return false;
    }

    private void StoreCachedQuery(string key, float[] vector)
    {
        lock (_cacheLock)
        {
            if (_queryCacheMap.TryGetValue(key, out var existing))
            {
                existing.Value = (key, vector);
                if (!ReferenceEquals(existing, _queryCacheLru.First))
                {
                    _queryCacheLru.Remove(existing);
                    _queryCacheLru.AddFirst(existing);
                }

                return;
            }

            if (_queryCacheMap.Count >= QueryCacheCapacity && _queryCacheLru.Last is { } lru)
            {
                _queryCacheLru.RemoveLast();
                _queryCacheMap.Remove(lru.Value.Key);
            }

            var node = _queryCacheLru.AddFirst((key, vector));
            _queryCacheMap[key] = node;
        }
    }

    private bool TryGetDiskCachedQuery(string key, out float[] vector)
    {
        if (_queryCachePath is null)
        {
            vector = [];
            return false;
        }

        lock (_diskCacheLock)
        {
            if (_disposed)
            {
                vector = [];
                return false;
            }

            var cache = EnsureDiskCacheLocked();
            if (cache is not null && cache.TryGet(_modelSignature, key, out var found))
            {
                vector = found;
                return true;
            }
        }

        vector = [];
        return false;
    }

    private void StoreDiskCachedQuery(string key, float[] vector)
    {
        if (_queryCachePath is null)
        {
            return;
        }

        lock (_diskCacheLock)
        {
            if (_disposed)
            {
                return;
            }

            EnsureDiskCacheLocked()?.Put(_modelSignature, key, vector);
        }
    }

    private PersistentQueryVectorCache? EnsureDiskCacheLocked()
    {
        if (_diskCache is not null || _queryCachePath is null)
        {
            return _diskCache;
        }

        try
        {
            _diskCache = new PersistentQueryVectorCache(_queryCachePath, PersistentQueryCacheCapacity);
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException)
        {
            // Fail-open on read-only environments.
            _diskCache = null;
        }

        return _diskCache;
    }

    private float[] EmbedCoreSingle(string prefixedText)
    {
        EnsureInitialized();

        var spIds = _tokenizer!.EncodeToIds(prefixedText);
        var tokenCount = Math.Min(spIds.Count, MaxSequenceLength - 2);
        var seqLen = tokenCount + 2;

        var inputIds = _reusableInputIds ??= new long[MaxSequenceLength];
        inputIds[0] = XlmrBosId;
        for (var i = 0; i < tokenCount; i++)
        {
            inputIds[i + 1] = MapSentencePieceToXlmr(spIds[i]);
        }

        inputIds[seqLen - 1] = XlmrEosId;

        long[] shape = [1L, seqLen];
        using var inputIdsVal = OrtValue.CreateTensorValueFromMemory(
            OrtMemoryInfo.DefaultInstance,
            inputIds.AsMemory(0, seqLen),
            shape);
        using var maskVal = OrtValue.CreateTensorValueFromMemory(
            OrtMemoryInfo.DefaultInstance,
            AllOnes512.AsMemory(0, seqLen),
            shape);
        using var tokenTypeVal = _hasTokenTypeIds
            ? OrtValue.CreateTensorValueFromMemory(
                OrtMemoryInfo.DefaultInstance,
                AllZeros512.AsMemory(0, seqLen),
                shape)
            : null;

        OrtValue[] inputValues = _hasTokenTypeIds
            ? [inputIdsVal, maskVal, tokenTypeVal!]
            : [inputIdsVal, maskVal];

        Interlocked.Increment(ref _inferenceCallCount);
        using var outputs = _session!.Run(_runOptions!, _inputNames!, inputValues, _outputNames!);
        var outputSpan = outputs[0].GetTensorDataAsSpan<float>();

        var dims = Dimensions;
        var scratch = _reusablePooled ??= new float[dims];
        var pooledSpan = scratch.AsSpan(0, dims);
        pooledSpan.Clear();

        for (var tokenIdx = 0; tokenIdx < seqLen; tokenIdx++)
        {
            TensorPrimitives.Add(pooledSpan, outputSpan.Slice(tokenIdx * dims, dims), pooledSpan);
        }

        TensorPrimitives.Divide(pooledSpan, seqLen, pooledSpan);
        var norm = TensorPrimitives.Norm(pooledSpan);
        if (norm > 1e-12f)
        {
            TensorPrimitives.Divide(pooledSpan, norm, pooledSpan);
        }

        var result = new float[dims];
        pooledSpan.CopyTo(result);
        return result;
    }

    private static long MapSentencePieceToXlmr(int spId) => spId switch
    {
        0 => XlmrUnkId,
        1 => XlmrBosId,
        2 => XlmrEosId,
        _ => spId + 1
    };

    private static string ComputeModelSignature(string modelPath)
    {
        try
        {
            var fi = new FileInfo(modelPath);
            return fi.Exists ? $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}" : "missing";
        }
        catch (IOException)
        {
            return "unknown";
        }
    }

    private void EnsureInitialized()
    {
        if (Volatile.Read(ref _initialized))
        {
            return;
        }

        lock (_initLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_initialized)
            {
                return;
            }

            using var stream = File.OpenRead(_tokenizerPath);
            var tokenizer = SentencePieceTokenizer.Create(stream, addBeginningOfSentence: false, addEndOfSentence: false);

            var tuning = GetOnnxTuning();
            using var options = new SessionOptions();
            options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
            options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
            options.IntraOpNumThreads = tuning.IntraOpNumThreads;
            options.InterOpNumThreads = tuning.InterOpNumThreads;

            var session = new InferenceSession(_modelPath, options);
            var runOptions = new RunOptions();
            var hasTokenTypeIds = session.InputMetadata.ContainsKey("token_type_ids");
            string[] inputNames = hasTokenTypeIds
                ? ["input_ids", "attention_mask", "token_type_ids"]
                : ["input_ids", "attention_mask"];
            string[] outputNames = [session.OutputNames[0]];

            _tokenizer = tokenizer;
            _session = session;
            _runOptions = runOptions;
            _hasTokenTypeIds = hasTokenTypeIds;
            _inputNames = inputNames;
            _outputNames = outputNames;
            Volatile.Write(ref _initialized, true);
        }
    }

    private OnnxTuningRecommendation GetOnnxTuning()
        => _cachedTuning ??= HardwareProbe.Detect().OnnxTuning;

    public void Dispose()
    {
        lock (_initLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Volatile.Write(ref _initialized, false);
            _runOptions?.Dispose();
            _runOptions = null;
            _session?.Dispose();
            _session = null;
            _tokenizer = null;
        }

        lock (_diskCacheLock)
        {
            _diskCache?.Dispose();
            _diskCache = null;
        }

        lock (_cacheLock)
        {
            _queryCacheMap.Clear();
            _queryCacheLru.Clear();
        }
    }

    private sealed class PersistentQueryVectorCache : IDisposable
    {
        private readonly string _connStr;
        private readonly int _capacity;
        private int _putsSinceEvictCheck;

        public PersistentQueryVectorCache(string path, int capacity)
        {
            _capacity = Math.Max(64, capacity);
            var dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }

            _connStr = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadWriteCreate,
                Cache = SqliteCacheMode.Default,
                Pooling = true,
                DefaultTimeout = 2
            }.ToString();

            using var conn = new SqliteConnection(_connStr);
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                PRAGMA journal_mode = WAL;
                PRAGMA synchronous = NORMAL;
                PRAGMA busy_timeout = 2000;
                CREATE TABLE IF NOT EXISTS query_vec_cache (
                    model_sig TEXT NOT NULL,
                    query_key TEXT NOT NULL,
                    vec BLOB NOT NULL,
                    last_used_ms INTEGER NOT NULL,
                    PRIMARY KEY (model_sig, query_key)
                ) WITHOUT ROWID;
                CREATE INDEX IF NOT EXISTS idx_qcache_lru ON query_vec_cache(last_used_ms);
                """;
            cmd.ExecuteNonQuery();
        }

        public bool TryGet(string modelSig, string queryKey, out float[] vector)
        {
            try
            {
                using var conn = new SqliteConnection(_connStr);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT vec FROM query_vec_cache WHERE model_sig = $sig AND query_key = $key LIMIT 1;";
                cmd.Parameters.AddWithValue("$sig", modelSig);
                cmd.Parameters.AddWithValue("$key", queryKey);
                var raw = cmd.ExecuteScalar();
                if (raw is byte[] bytes && bytes.Length == KnowledgeDb.EmbeddingDimensions * sizeof(float))
                {
                    var result = new float[KnowledgeDb.EmbeddingDimensions];
                    MemoryMarshal.Cast<byte, float>(bytes.AsSpan()).CopyTo(result);
                    vector = result;
                    return true;
                }
            }
            catch (SqliteException)
            {
                // Fail-open on lock/IO contention.
            }

            vector = [];
            return false;
        }

        public void Put(string modelSig, string queryKey, float[] vector)
        {
            try
            {
                var blob = MemoryMarshal.AsBytes(vector.AsSpan()).ToArray();
                var nowMs = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

                using var conn = new SqliteConnection(_connStr);
                conn.Open();
                using var tx = conn.BeginTransaction(deferred: false);

                using (var up = conn.CreateCommand())
                {
                    up.Transaction = tx;
                    up.CommandText = """
                        INSERT INTO query_vec_cache (model_sig, query_key, vec, last_used_ms)
                        VALUES ($sig, $key, $vec, $ts)
                        ON CONFLICT(model_sig, query_key) DO UPDATE SET
                            vec = excluded.vec,
                            last_used_ms = excluded.last_used_ms;
                        """;
                    up.Parameters.AddWithValue("$sig", modelSig);
                    up.Parameters.AddWithValue("$key", queryKey);
                    up.Parameters.Add("$vec", SqliteType.Blob).Value = blob;
                    up.Parameters.Add("$ts", SqliteType.Integer).Value = nowMs;
                    up.ExecuteNonQuery();
                }

                if (++_putsSinceEvictCheck >= 32)
                {
                    _putsSinceEvictCheck = 0;
                    using var countCmd = conn.CreateCommand();
                    countCmd.Transaction = tx;
                    countCmd.CommandText = "SELECT COUNT(*) FROM query_vec_cache;";
                    var count = Convert.ToInt32(countCmd.ExecuteScalar());
                    if (count > _capacity)
                    {
                        var evict = count - _capacity + (_capacity / 8);
                        using var del = conn.CreateCommand();
                        del.Transaction = tx;
                        del.CommandText = """
                            DELETE FROM query_vec_cache
                            WHERE (model_sig, query_key) IN (
                                SELECT model_sig, query_key FROM query_vec_cache
                                ORDER BY last_used_ms ASC
                                LIMIT $evict
                            );
                            """;
                        del.Parameters.Add("$evict", SqliteType.Integer).Value = evict;
                        del.ExecuteNonQuery();
                    }
                }

                tx.Commit();
            }
            catch (SqliteException)
            {
                // Best-effort cache write; never fail inference.
            }
        }

        public int Count(string modelSig)
        {
            try
            {
                using var conn = new SqliteConnection(_connStr);
                conn.Open();
                using var cmd = conn.CreateCommand();
                cmd.CommandText = "SELECT COUNT(*) FROM query_vec_cache WHERE model_sig = $sig;";
                cmd.Parameters.AddWithValue("$sig", modelSig);
                return Convert.ToInt32(cmd.ExecuteScalar());
            }
            catch (SqliteException)
            {
                return 0;
            }
        }

        public void Dispose()
        {
            using var conn = new SqliteConnection(_connStr);
            SqliteConnection.ClearPool(conn);
        }
    }
}
