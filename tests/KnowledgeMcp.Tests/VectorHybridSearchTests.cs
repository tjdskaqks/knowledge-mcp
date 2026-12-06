using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Mcp;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Tests;

public sealed class VectorHybridSearchTests : IDisposable
{
    private readonly string _tempDir;
    private readonly KnowledgeDb _db;
    private readonly KnowledgeRepository _repository;

    public VectorHybridSearchTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-vec-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "knowledge.sqlite");
        _db = KnowledgeDb.Initialize(dbPath);
        _repository = new KnowledgeRepository(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        if (!Directory.Exists(_tempDir))
        {
            return;
        }

        try
        {
            Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Ignore transient cleanup race on Windows.
        }
    }

    [Fact]
    public void KnowledgeDb_LoadsSqliteVecExtension_AndEnablesVectorSearch()
    {
        Assert.True(_db.VectorEnabled, "Expected vec0.dll to load and enable sqlite-vec.");
    }

    [Fact]
    public async Task SearchHybrid_FindsPureSemanticMatch_EvenWithZeroLexicalOverlap()
    {
        var now = DateTimeOffset.UtcNow;
        await _repository.UpsertBatchAsync([
            new KnowledgeDocument("note:alpha", "note", "Rust Tokio Benchmarks", null, now, "Async runtime memory tests", "rust", "Low-level tokio executor details", now),
            new KnowledgeDocument("note:beta", "note", "바다 낚시 파고 출조 규칙", null, now, "파고 1.5m 초과 시 No-Go", "낚시,해양", "물때와 파도 높이 안전 기준", now)
        ]);

        await _repository.UpsertVectorAsync("note:alpha", BasisVector(0));
        await _repository.UpsertVectorAsync("note:beta", BasisVector(1));

        Assert.Equal(2, await _repository.VectorCountAsync());

        // Query shares ZERO lexical tokens with note:beta, but vector aligns with axis 1
        var results = await _repository.SearchHybridAsync("선박 항해 기상 위험", BasisVector(1), kind: null, limit: 5);

        Assert.NotEmpty(results);
        Assert.Equal("note:beta", results[0].Id);
    }

    [Fact]
    public async Task SearchHybrid_RrfBoostsDocumentMatchingBothLexicalAndVector()
    {
        var now = DateTimeOffset.UtcNow;
        await _repository.UpsertBatchAsync([
            new KnowledgeDocument("note:lex-only", "note", "하이브리드 검색 키워드 전용", null, now.AddMinutes(-1), "하이브리드 검색 문서", "search", "하이브리드 검색 설명", now),
            new KnowledgeDocument("note:vec-only", "note", "완전히 다른 제목의 문서", null, now.AddMinutes(-2), "관련 없는 단어들", "other", "유사 벡터만 가진 문서", now),
            new KnowledgeDocument("note:both", "note", "하이브리드 검색 RRF 융합", null, now.AddMinutes(-3), "하이브리드 검색과 벡터 결합", "search,vec", "하이브리드 검색 시맨틱 RRF", now)
        ]);

        // lex-only -> axis 2 (orthogonal to query), vec-only -> axis 0, both -> axis 0 (slightly tilted)
        await _repository.UpsertVectorAsync("note:lex-only", BasisVector(2));
        await _repository.UpsertVectorAsync("note:vec-only", BasisVector(0));
        await _repository.UpsertVectorAsync("note:both", BlendedVector(0, 0.99f, 1, 0.14f));

        var results = await _repository.SearchHybridAsync("하이브리드", BasisVector(0), kind: null, limit: 3);

        Assert.Equal(3, results.Count);
        Assert.Equal("note:both", results[0].Id);
    }

    [Fact]
    public async Task SearchHybrid_RespectsKindFilter_AndVectorUpsertIsIdempotent()
    {
        var now = DateTimeOffset.UtcNow;
        await _repository.UpsertBatchAsync([
            new KnowledgeDocument("hn:1", "hn", "HN Vector Story", "https://example.com/1", now, "HN summary", "hn", "HN body", now),
            new KnowledgeDocument("note:1", "note", "Note Vector ADR", null, now, "Note summary", "note", "Note body", now)
        ]);

        await _repository.UpsertVectorAsync("hn:1", BasisVector(0));
        await _repository.UpsertVectorAsync("note:1", BasisVector(1));
        // Re-upsert note:1 onto axis 0 to verify replace without duplicate rows
        await _repository.UpsertVectorAsync("note:1", BasisVector(0));

        Assert.Equal(2, await _repository.VectorCountAsync());

        var onlyNotes = await _repository.SearchHybridAsync("unrelated_query", BasisVector(0), kind: "note", limit: 5);
        Assert.Single(onlyNotes);
        Assert.Equal("note:1", onlyNotes[0].Id);
    }

    [Fact]
    public async Task KnowledgeTools_AddNote_EmbedsImmediately_AndSearchFindsSemantically()
    {
        var fakeEmbedder = new FakeEmbeddingProvider(text =>
            text.Contains("파도", StringComparison.Ordinal) || text.Contains("파고", StringComparison.Ordinal)
                ? BasisVector(5)
                : BasisVector(9));

        var tools = new KnowledgeTools(_repository, fakeEmbedder);
        var added = await tools.AddNote("해양 출조 안전 수칙", "파고 1.5m 초과 시 출항을 금지합니다.", "adr,outdoor");

        Assert.Equal(1, await _repository.VectorCountAsync());

        var found = await tools.SearchTechRadar("높은 파도 위험 기준", kind: "note", limit: 5);
        Assert.Contains(found, r => r.Id == added.Id);
    }

    [Fact]
    public async Task LocalOnnxEmbeddingProvider_KoreanSemanticSimilarity_RanksRelatedHigher()
    {
        var modelDir = LocalOnnxEmbeddingProvider.ResolveDefaultModelDirectory();
        if (!LocalOnnxEmbeddingProvider.IsModelAvailable(modelDir))
        {
            return;
        }

        using var provider = new LocalOnnxEmbeddingProvider(modelDir);
        var query = await provider.EmbedQueryAsync("바다 낚시 출조 파도 높이 안전 기준");
        var related = await provider.EmbedPassageAsync("해양 기상 파고 1.5m 초과 시 낚시 출항 금지 및 물때 확인");
        var unrelated = await provider.EmbedPassageAsync("Rust tokio async executor work-stealing scheduler internals");

        Assert.Equal(384, query.Length);

        var simRelated = DotProduct(query, related);
        var simUnrelated = DotProduct(query, unrelated);

        Assert.True(
            simRelated > simUnrelated + 0.05f,
            $"Expected Korean related similarity ({simRelated:F4}) > unrelated ({simUnrelated:F4}) + 0.05");
    }

    private static float[] BasisVector(int axis)
    {
        var v = new float[KnowledgeDb.EmbeddingDimensions];
        v[axis] = 1.0f;
        return v;
    }

    private static float[] BlendedVector(int axisA, float weightA, int axisB, float weightB)
    {
        var v = new float[KnowledgeDb.EmbeddingDimensions];
        v[axisA] = weightA;
        v[axisB] = weightB;
        var norm = MathF.Sqrt(weightA * weightA + weightB * weightB);
        v[axisA] /= norm;
        v[axisB] /= norm;
        return v;
    }

    private static float DotProduct(float[] a, float[] b)
        => a.Zip(b, static (x, y) => x * y).Sum();

    private sealed class FakeEmbeddingProvider(Func<string, float[]> embed) : IEmbeddingProvider
    {
        public int Dimensions => KnowledgeDb.EmbeddingDimensions;

        public Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default)
            => Task.FromResult(embed(text));

        public Task<float[]> EmbedPassageAsync(string text, CancellationToken ct = default)
            => Task.FromResult(embed(text));
    }
}
