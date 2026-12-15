using KnowledgeMcp.Diagnostics;
using KnowledgeMcp.Storage;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace KnowledgeMcp.Embeddings;

public sealed class LocalOnnxEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    private const int MaxSequenceLength = 512;
    private const int QueryCacheCapacity = 256;
    private const long XlmrBosId = 0;
    private const long XlmrEosId = 2;
    private const long XlmrUnkId = 3;

    [ThreadStatic]
    private static List<NamedOnnxValue>? _reusableInputs;

    private readonly string _modelPath;
    private readonly string _tokenizerPath;
    private readonly Lock _initLock = new();
    private readonly Lock _cacheLock = new();
    private readonly Dictionary<string, LinkedListNode<(string Key, float[] Vector)>> _queryCacheMap = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, float[] Vector)> _queryCacheLru = new();

    private InferenceSession? _session;
    private SentencePieceTokenizer? _tokenizer;
    private bool _hasTokenTypeIds;
    private bool _disposed;
    private long _inferenceCallCount;
    private OnnxTuningRecommendation? _cachedTuning;

    public LocalOnnxEmbeddingProvider(string modelDirectory)
    {
        var fullDir = Path.GetFullPath(modelDirectory);
        _modelPath = Path.Combine(fullDir, "model_quantized.onnx");
        _tokenizerPath = Path.Combine(fullDir, "sentencepiece.bpe.model");
    }

    public int Dimensions => KnowledgeDb.EmbeddingDimensions;

    internal long InferenceCallCount => Volatile.Read(ref _inferenceCallCount);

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

        return Task.Run(() =>
        {
            if (TryGetCachedQuery(cacheKey, out var hit))
            {
                return hit;
            }

            var vector = EmbedCoreSingle($"query: {cacheKey}");
            StoreCachedQuery(cacheKey, vector);
            return (float[])vector.Clone();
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
        var maxParallelism = Math.Clamp(tuning.BatchMaxParallelism, 1, Math.Max(1, Math.Min(batchSize, 4)));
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

    private float[] EmbedCoreSingle(string prefixedText)
    {
        EnsureInitialized();

        var spIds = _tokenizer!.EncodeToIds(prefixedText);
        var tokenCount = Math.Min(spIds.Count, MaxSequenceLength - 2);
        var seqLen = tokenCount + 2;

        var inputIds = new long[seqLen];
        var attentionMask = new long[seqLen];
        inputIds[0] = XlmrBosId;
        attentionMask[0] = 1;

        for (var i = 0; i < tokenCount; i++)
        {
            inputIds[i + 1] = MapSentencePieceToXlmr(spIds[i]);
            attentionMask[i + 1] = 1;
        }

        inputIds[seqLen - 1] = XlmrEosId;
        attentionMask[seqLen - 1] = 1;

        int[] shape = [1, seqLen];
        var inputs = RentInputsList();
        try
        {
            inputs.Add(NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(inputIds, shape)));
            inputs.Add(NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(attentionMask, shape)));

            if (_hasTokenTypeIds)
            {
                inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(new long[seqLen], shape)));
            }

            Interlocked.Increment(ref _inferenceCallCount);
            using var results = _session!.Run(inputs);
            var output = results[0].AsTensor<float>();

            var dims = Dimensions;
            var pooled = new float[dims];

            if (output is DenseTensor<float> dense)
            {
                var span = dense.Buffer.Span;
                for (var tokenIdx = 0; tokenIdx < seqLen; tokenIdx++)
                {
                    var rowOffset = tokenIdx * dims;
                    for (var dim = 0; dim < dims; dim++)
                    {
                        pooled[dim] += span[rowOffset + dim];
                    }
                }
            }
            else
            {
                for (var tokenIdx = 0; tokenIdx < seqLen; tokenIdx++)
                {
                    for (var dim = 0; dim < dims; dim++)
                    {
                        pooled[dim] += output[0, tokenIdx, dim];
                    }
                }
            }

            NormalizeMeanPooled(pooled, seqLen);
            return pooled;
        }
        finally
        {
            inputs.Clear();
        }
    }

    private static List<NamedOnnxValue> RentInputsList()
    {
        var list = _reusableInputs ??= new List<NamedOnnxValue>(3);
        list.Clear();
        return list;
    }

    private static void NormalizeMeanPooled(float[] pooled, int validTokenCount)
    {
        var invCount = 1f / validTokenCount;
        var sumSquares = 0f;
        for (var dim = 0; dim < pooled.Length; dim++)
        {
            var val = pooled[dim] * invCount;
            pooled[dim] = val;
            sumSquares += val * val;
        }

        var norm = MathF.Sqrt(sumSquares);
        if (norm <= 1e-12f)
        {
            return;
        }

        var invNorm = 1f / norm;
        for (var dim = 0; dim < pooled.Length; dim++)
        {
            pooled[dim] *= invNorm;
        }
    }

    private static long MapSentencePieceToXlmr(int spId) => spId switch
    {
        0 => XlmrUnkId,
        1 => XlmrBosId,
        2 => XlmrEosId,
        _ => spId + 1
    };

    private void EnsureInitialized()
    {
        if (_session is not null && _tokenizer is not null)
        {
            return;
        }

        lock (_initLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_session is not null && _tokenizer is not null)
            {
                return;
            }

            using var stream = File.OpenRead(_tokenizerPath);
            _tokenizer = SentencePieceTokenizer.Create(stream, addBeginningOfSentence: false, addEndOfSentence: false);

            var tuning = GetOnnxTuning();
            using var options = new SessionOptions();
            options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
            options.ExecutionMode = ExecutionMode.ORT_SEQUENTIAL;
            options.IntraOpNumThreads = tuning.IntraOpNumThreads;
            options.InterOpNumThreads = tuning.InterOpNumThreads;

            _session = new InferenceSession(_modelPath, options);
            _hasTokenTypeIds = _session.InputMetadata.ContainsKey("token_type_ids");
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
            _session?.Dispose();
            _session = null;
            _tokenizer = null;
        }

        lock (_cacheLock)
        {
            _queryCacheMap.Clear();
            _queryCacheLru.Clear();
        }
    }
}
