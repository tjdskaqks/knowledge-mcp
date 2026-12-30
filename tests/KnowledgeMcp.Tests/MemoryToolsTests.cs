using System.Globalization;
using System.Reflection;
using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Mcp;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Storage;
using ModelContextProtocol.Server;

namespace KnowledgeMcp.Tests;

public sealed class MemoryToolsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly KnowledgeDb _db;
    private readonly MemoryRepository _memoryRepository;
    private readonly KnowledgeRepository _knowledgeRepository;

    public MemoryToolsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-mem-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        var dbPath = Path.Combine(_tempDir, "knowledge.sqlite");
        _db = KnowledgeDb.Initialize(dbPath);
        _memoryRepository = new MemoryRepository(_db);
        _knowledgeRepository = new KnowledgeRepository(_db);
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
    public async Task Remember_ValidatesCategoryAndMaxLength_PokaYoke_BeforeEmbedding()
    {
        var embedCallCount = 0;
        var embedder = new FakeEmbeddingProvider(_ =>
        {
            embedCallCount++;
            return BasisVector(0);
        });
        var tools = new MemoryTools(_memoryRepository, embedder);

        var catEx = await Assert.ThrowsAsync<ArgumentException>(
            () => tools.Remember("항상 한국어로 답변한다.", category: "invalid_cat"));
        Assert.Contains("preference, decision, gotcha, handoff, todo, checkpoint", catEx.Message, StringComparison.Ordinal);

        var hugeFact = new string('가', MemoryRepository.MaxFactLength + 1);
        var splitResult = await tools.Remember(hugeFact, category: "decision");
        Assert.True(splitResult.WasSplit);
        Assert.False(string.IsNullOrWhiteSpace(splitResult.DetailDocId));
        Assert.True(splitResult.Memory.Fact.Length <= MemoryRepository.MaxFactLength);
        Assert.Contains(splitResult.DetailDocId!, splitResult.Hint ?? string.Empty, StringComparison.Ordinal);
        Assert.Equal(1, embedCallCount);
    }

    [Fact]
    public async Task Remember_WithCheckpointCategoryAndSlot_UpsertsDeterministically_With7DayDefaultTtl()
    {
        var embedder = new FakeEmbeddingProvider(static _ => BasisVector(5));
        var tools = new MemoryTools(_memoryRepository, embedder);

        var before = DateTimeOffset.UtcNow;
        var created = await tools.Remember(
            "Slice 1/3 완료 (commit a1b2c3), 다음 Slice 2 진행",
            "checkpoint",
            project: "outdoor-pwa",
            slot: "active-goal");

        Assert.Equal("created", created.Status);
        Assert.Equal("mem:outdoor-pwa:checkpoint:active-goal", created.Memory.Id);
        Assert.NotNull(created.Memory.ExpiresAt);
        var expiresAt = DateTimeOffset.Parse(created.Memory.ExpiresAt, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal);
        var ttlDays = (expiresAt - before).TotalDays;
        Assert.InRange(ttlDays, 6.9, 7.1);
        Assert.Equal(1, await _memoryRepository.MemoryCountAsync());
        Assert.Equal(1, await _memoryRepository.MemoryVectorCountAsync());

        var updated = await tools.Remember(
            "Slice 2/3 완료 (commit d4e5f6), 다음 Slice 3 진행",
            "checkpoint",
            project: "outdoor-pwa",
            slot: "Active Goal");

        Assert.Equal("updated_slot", updated.Status);
        Assert.Equal("mem:outdoor-pwa:checkpoint:active-goal", updated.Memory.Id);
        Assert.Equal(1, await _memoryRepository.MemoryCountAsync());
        Assert.Equal(1, await _memoryRepository.MemoryVectorCountAsync());

        var context = await tools.GetProjectContext("outdoor-pwa");
        Assert.Single(context.ActiveCheckpoints);
        Assert.Contains("Slice 2/3 완료", context.ActiveCheckpoints[0].Fact, StringComparison.Ordinal);
    }

    [Fact]
    public void AllMcpTools_DeclareOpenWorldFalse()
    {
        var toolAttrs = typeof(KnowledgeTools).GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Concat(typeof(MemoryTools).GetMethods(BindingFlags.Public | BindingFlags.Instance))
            .Select(static m => m.GetCustomAttribute<McpServerToolAttribute>())
            .Where(static a => a is not null)
            .Select(static a => a!)
            .ToArray();

        Assert.Equal(9, toolAttrs.Length);
        Assert.All(toolAttrs, static attr => Assert.False(attr.OpenWorld));
    }

    [Fact]
    public async Task Remember_NearDuplicateVector_MergesInPlace_AndRelatedVector_ReturnsConflictHint()
    {
        // Angle ~10 deg => cosine similarity ~0.985 => distance ~0.015 (< 0.08 -> auto merge)
        // Angle ~32 deg => cosine similarity ~0.848 => distance ~0.152 (0.08..0.22 -> conflict hint)
        var embedder = new FakeEmbeddingProvider(text =>
        {
            if (text.Contains("첫 번째", StringComparison.Ordinal))
            {
                return BasisVector(0);
            }

            return text.Contains("거의 동일", StringComparison.Ordinal)
                ? BlendedVector(0, 0.985f, 1, 0.173f)
                : BlendedVector(0, 0.85f, 2, 0.527f);
        });

        var tools = new MemoryTools(_memoryRepository, embedder);

        var first = await tools.Remember("첫 번째 정책: 에어코리아는 시도별 묶음 조회를 사용한다.", "decision", project: "outdoor-pwa");
        Assert.Equal("created", first.Status);
        Assert.Equal(1, await _memoryRepository.MemoryCountAsync());

        var merged = await tools.Remember("거의 동일한 정책: 에어코리아는 시도별 묶음 조회를 사용한다.", "decision", project: "outdoor-pwa");
        Assert.Equal("merged_duplicate", merged.Status);
        Assert.Equal(first.Memory.Id, merged.Memory.Id);
        Assert.Equal(1, await _memoryRepository.MemoryCountAsync());
        Assert.Equal(1, await _memoryRepository.MemoryVectorCountAsync());

        var related = await tools.Remember("변경된 정책: 에어코리아는 운영계정 승인 후 측정소 단건 조회도 허용한다.", "decision", project: "outdoor-pwa");
        Assert.Equal("created", related.Status);
        Assert.Equal(2, await _memoryRepository.MemoryCountAsync());
        Assert.NotNull(related.SimilarExisting);
        Assert.Contains(related.SimilarExisting, m => m.Id == first.Memory.Id);
        Assert.False(string.IsNullOrWhiteSpace(related.Hint));
    }

    [Fact]
    public async Task Remember_WithSupersedeId_ReplacesOldMemoryAndVectorAtomically()
    {
        var embedder = new FakeEmbeddingProvider(static _ => BasisVector(2));
        var tools = new MemoryTools(_memoryRepository, embedder);

        var oldMem = await tools.Remember("이전 기본 TTS는 Gemini 3.8 Flash 단일 사용", "decision", project: "video-factory");
        var replaced = await tools.Remember(
            "신규 기본 TTS는 Google Cloud Chirp 3: HD 우선 + Gemini Batch 병행",
            "decision",
            project: "video-factory",
            supersede_id: oldMem.Memory.Id);

        Assert.Equal("created", replaced.Status);
        Assert.Equal(oldMem.Memory.Id, replaced.SupersededId);
        Assert.Equal(1, await _memoryRepository.MemoryCountAsync());
        Assert.Equal(1, await _memoryRepository.MemoryVectorCountAsync());
    }

    [Fact]
    public async Task Recall_CombinesProjectAndGlobalViaHybridRrf_AndIsolatesKnowledgeDocs()
    {
        var now = DateTimeOffset.UtcNow;
        await _knowledgeRepository.UpsertAsync(new KnowledgeDocument(
            "hn:999",
            "hn",
            "기상청 단기예보 뉴스",
            "https://example.com/kma",
            now,
            "기상청 뉴스 요약",
            "hn",
            "기상청 뉴스 본문",
            now));

        var embedder = new FakeEmbeddingProvider(text =>
            text.Contains("기상청", StringComparison.Ordinal) || text.Contains("파고", StringComparison.Ordinal)
                ? BasisVector(3)
                : BasisVector(7));

        var tools = new MemoryTools(_memoryRepository, embedder);

        await tools.Remember("모든 답변은 한국어로 간결하게 작성하고 테스트 통과 후 보고한다.", "preference", project: "global");
        await tools.Remember("기상청 단기예보 -999 결측치는 파서 단계에서 null로 정규화한다.", "gotcha", project: "outdoor-pwa");
        await tools.Remember("The Met API는 v1.1/search로 페이징 호출한다.", "gotcha", project: "video-factory");

        var recalled = await tools.Recall("기상청", project: "outdoor-pwa", limit: 5);

        Assert.NotEmpty(recalled);
        Assert.Equal("outdoor-pwa", recalled[0].Project);
        Assert.DoesNotContain(recalled, static m => m.Project == "video-factory");
        Assert.DoesNotContain(recalled, static m => m.Id == "hn:999");

        var docs = await _knowledgeRepository.SearchAsync("기상청");
        Assert.Single(docs);
        Assert.Equal("hn:999", docs[0].Id);
    }

    [Fact]
    public async Task GetProjectContext_ReturnsGlobalAndProjectSections_PrunesExpired_AndForgetDeletes()
    {
        var embedder = new FakeEmbeddingProvider(static _ => BasisVector(4));
        var tools = new MemoryTools(_memoryRepository, embedder);

        await tools.Remember("항상 .NET 11 + TDD Red-Green으로 개발한다.", "preference");
        var handoff = await tools.Remember("VerdictEngine 4대 활동 테스트 완료, 다음은 WebPush VAPID 구현.", "handoff", project: "outdoor-pwa");
        var gotcha = await tools.Remember("에어코리아 일 500건 한도 때문에 시도별 묶음 조회 필수.", "gotcha", project: "outdoor-pwa");

        Assert.NotNull(handoff.Memory.ExpiresAt);
        Assert.Null(gotcha.Memory.ExpiresAt);

        // Insert an already-expired handoff directly via repository to verify automatic pruning
        await _memoryRepository.RememberAsync(
            fact: "이미 만료된 옛날 작업 인계",
            category: "handoff",
            project: "outdoor-pwa",
            embedding: BasisVector(4),
            ttlDays: 1,
            nowOverride: DateTimeOffset.UtcNow.AddDays(-5));

        var context = await tools.GetProjectContext("outdoor-pwa");

        Assert.Single(context.GlobalPreferences);
        Assert.Single(context.ActiveHandoffsAndTodos);
        Assert.Equal(handoff.Memory.Id, context.ActiveHandoffsAndTodos[0].Id);
        Assert.Single(context.ProjectDecisionsAndGotchas);
        Assert.Equal(gotcha.Memory.Id, context.ProjectDecisionsAndGotchas[0].Id);

        var forgotten = await tools.Forget(handoff.Memory.Id);
        Assert.True(forgotten.Deleted);

        var afterForget = await tools.GetProjectContext("outdoor-pwa");
        Assert.Empty(afterForget.ActiveHandoffsAndTodos);
        Assert.Equal(2, await _memoryRepository.MemoryVectorCountAsync());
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

    private sealed class FakeEmbeddingProvider(Func<string, float[]> embed) : IEmbeddingProvider
    {
        public int Dimensions => KnowledgeDb.EmbeddingDimensions;

        public Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default)
            => Task.FromResult(embed(text));

        public Task<float[]> EmbedPassageAsync(string text, CancellationToken ct = default)
            => Task.FromResult(embed(text));
    }
}
