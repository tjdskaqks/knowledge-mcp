using KnowledgeMcp.Storage;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Microsoft.ML.Tokenizers;

namespace KnowledgeMcp.Embeddings;

public sealed class LocalOnnxEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    private const int MaxSequenceLength = 512;
    private const long XlmrBosId = 0;
    private const long XlmrEosId = 2;
    private const long XlmrUnkId = 3;

    private readonly string _modelPath;
    private readonly string _tokenizerPath;
    private readonly Lock _initLock = new();
    private InferenceSession? _session;
    private SentencePieceTokenizer? _tokenizer;
    private bool _hasTokenTypeIds;
    private bool _disposed;

    public LocalOnnxEmbeddingProvider(string modelDirectory)
    {
        var fullDir = Path.GetFullPath(modelDirectory);
        _modelPath = Path.Combine(fullDir, "model_quantized.onnx");
        _tokenizerPath = Path.Combine(fullDir, "sentencepiece.bpe.model");
    }

    public int Dimensions => KnowledgeDb.EmbeddingDimensions;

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

    public Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default)
        => Task.Run(() => EmbedCore($"query: {text}"), ct);

    public Task<float[]> EmbedPassageAsync(string text, CancellationToken ct = default)
        => Task.Run(() => EmbedCore($"passage: {text}"), ct);

    public static string BuildDocumentEmbeddingText(KnowledgeDocument doc)
    {
        var bodyPreview = doc.BodyMd.Length <= 1500 ? doc.BodyMd : doc.BodyMd[..1500];
        return $"{doc.Title}\n{doc.OneLineSummary}\n{doc.Tags}\n{bodyPreview}";
    }

    private float[] EmbedCore(string prefixedText)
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
        var inputs = new List<NamedOnnxValue>(3)
        {
            NamedOnnxValue.CreateFromTensor("input_ids", new DenseTensor<long>(inputIds, shape)),
            NamedOnnxValue.CreateFromTensor("attention_mask", new DenseTensor<long>(attentionMask, shape))
        };

        if (_hasTokenTypeIds)
        {
            inputs.Add(NamedOnnxValue.CreateFromTensor("token_type_ids", new DenseTensor<long>(new long[seqLen], shape)));
        }

        using var results = _session!.Run(inputs);
        var output = results[0].AsTensor<float>();

        var pooled = new float[Dimensions];
        for (var tokenIdx = 0; tokenIdx < seqLen; tokenIdx++)
        {
            for (var dim = 0; dim < Dimensions; dim++)
            {
                pooled[dim] += output[0, tokenIdx, dim];
            }
        }

        var sumSquares = 0f;
        for (var dim = 0; dim < Dimensions; dim++)
        {
            pooled[dim] /= seqLen;
            sumSquares += pooled[dim] * pooled[dim];
        }

        var norm = MathF.Sqrt(sumSquares);
        if (norm <= 1e-12f)
        {
            return pooled;
        }

        for (var dim = 0; dim < Dimensions; dim++)
        {
            pooled[dim] /= norm;
        }

        return pooled;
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

            using var options = new SessionOptions();
            options.GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL;
            options.IntraOpNumThreads = Math.Max(1, Environment.ProcessorCount / 2);

            _session = new InferenceSession(_modelPath, options);
            _hasTokenTypeIds = _session.InputMetadata.ContainsKey("token_type_ids");
        }
    }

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
    }
}
