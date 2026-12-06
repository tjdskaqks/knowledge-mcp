using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Tests;

public sealed class KnowledgeRepositoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;
    private readonly KnowledgeDb _db;
    private readonly KnowledgeRepository _repository;

    public KnowledgeRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "knowledge.sqlite");
        _db = KnowledgeDb.Initialize(_dbPath);
        _repository = new KnowledgeRepository(_db);
    }

    public void Dispose()
    {
        _db.Dispose();
        if (Directory.Exists(_tempDir))
        {
            try
            {
                Directory.Delete(_tempDir, recursive: true);
            }
            catch (IOException)
            {
                // Ignore transient Windows file handle release timing in temp folder cleanup.
            }
        }
    }

    [Fact]
    public async Task Upsert_SameIdTwice_UpdatesWithoutDuplicatingAndSyncsFts5()
    {
        var now = DateTimeOffset.UtcNow;
        var original = new KnowledgeDocument(
            Id: "hn:1001",
            Kind: "hn",
            Title: "원본 아키텍처 문서",
            SourceUrl: "https://example.com/1",
            PublishedAt: now,
            OneLineSummary: "구버전 요약 내용입니다.",
            Tags: "hn,dotnet",
            BodyMd: "초기 본문에만 존재하는 올드키워드입니다.",
            CollectedAt: now);

        await _repository.UpsertAsync(original);

        var updated = original with
        {
            Title = "개정된 토크나이저 문서",
            OneLineSummary = "신버전 요약 내용입니다.",
            BodyMd = "수정된 본문에는 뉴키워드가 들어갑니다."
        };

        await _repository.UpsertAsync(updated);

        Assert.Equal(1, await _repository.CountAsync());

        var byId = await _repository.GetByIdAsync("hn:1001");
        Assert.NotNull(byId);
        Assert.Equal("개정된 토크나이저 문서", byId.Title);

        var oldSearch = await _repository.SearchAsync("올드키워드");
        Assert.Empty(oldSearch);

        var newSearch = await _repository.SearchAsync("뉴키워드");
        Assert.Single(newSearch);
        Assert.Equal("hn:1001", newSearch[0].Id);
    }

    [Fact]
    public async Task Search_KoreanThreeOrMoreChars_MatchesViaTrigramFts5()
    {
        var now = DateTimeOffset.UtcNow;
        await _repository.UpsertBatchAsync([
            new KnowledgeDocument(
                "note:fts5-trigram",
                "note",
                "SQLite FTS5 한국어 토크나이저 선택",
                null,
                now,
                "조사 분리가 안 되는 unicode61 대신 trigram 토크나이저를 사용합니다.",
                "sqlite,fts5,한국어",
                "기상청 단기예보와 아키텍처 노트 검색 정확도를 높입니다.",
                now),
            new KnowledgeDocument(
                "hn:2002",
                "hn",
                "Rust async runtime benchmarks",
                "https://example.com/rust",
                now,
                "Benchmarking tokio and monoio.",
                "rust,async",
                "Detailed memory benchmarks for Rust async runtimes.",
                now)
        ]);

        var results = await _repository.SearchAsync("토크나이저");

        Assert.Single(results);
        Assert.Equal("note:fts5-trigram", results[0].Id);

        var bodyResults = await _repository.SearchAsync("단기예보");
        Assert.Single(bodyResults);
        Assert.Equal("note:fts5-trigram", bodyResults[0].Id);
    }

    [Theory]
    [InlineData("낚시", "note:outdoor-fishing")]
    [InlineData("캠핑", "note:outdoor-camping")]
    [InlineData("AI", "hn:ai-agent")]
    [InlineData("C#", "note:csharp-14")]
    public async Task Search_OneOrTwoCharQuery_FallsBackToParameterizedLike(string shortQuery, string expectedId)
    {
        var now = DateTimeOffset.UtcNow;
        await _repository.UpsertBatchAsync([
            new KnowledgeDocument("note:outdoor-fishing", "note", "바다 낚시 출조 기준", null, now, "파고 1.5m 초과 시 No-Go", "낚시,해양", "물때와 파고 판정 규칙", now),
            new KnowledgeDocument("note:outdoor-camping", "note", "강풍 캠핑 타프 안전", null, now, "풍속 10m/s 초과 시 철수", "캠핑,기상", "일교차 결로 주의", now),
            new KnowledgeDocument("hn:ai-agent", "hn", "AI Agent Skills Benchmark", "https://example.com/ai", now, "Evaluating local MCP tool usage", "ai,mcp", "Practical AI coding workflows", now),
            new KnowledgeDocument("note:csharp-14", "note", "C# 14 Primary Constructors", null, now, "Modern .NET 11 patterns", "dotnet,csharp", "Using C# 14 collection expressions", now)
        ]);

        var results = await _repository.SearchAsync(shortQuery);

        Assert.Contains(results, r => r.Id == expectedId);
    }

    [Fact]
    public async Task Search_MixedShortAndLongTerms_ReturnsMatchingDocuments()
    {
        var now = DateTimeOffset.UtcNow;
        await _repository.UpsertBatchAsync([
            new KnowledgeDocument("hn:ai-agents", "hn", "AI 에이전트 실전 아키텍처", "https://example.com/1", now, "로컬 MCP 기반 에이전트 설계", "ai,agent", "에이전트 토큰 절약 패턴", now),
            new KnowledgeDocument("hn:other-agent", "hn", "부동산 에이전트 플랫폼", "https://example.com/2", now, "매물 검색 서비스", "realestate", "일반 에이전트 서비스 소개", now)
        ]);

        var results = await _repository.SearchAsync("AI 에이전트");

        Assert.Single(results);
        Assert.Equal("hn:ai-agents", results[0].Id);
    }

    [Theory]
    [InlineData("google-gemini/gemini-cli")]
    [InlineData("dotnet-11")]
    [InlineData("v2.4.1")]
    public async Task Search_SpecialFtsPunctuation_DoesNotThrowAndMatches(string query)
    {
        var now = DateTimeOffset.UtcNow;
        await _repository.UpsertAsync(new KnowledgeDocument(
            "rel:gemini-cli",
            "release",
            "google-gemini/gemini-cli v2.4.1 on dotnet-11",
            "https://github.com/google-gemini/gemini-cli/releases/tag/v2.4.1",
            now,
            "Release notes for google-gemini/gemini-cli v2.4.1 with dotnet-11 support.",
            "release,cli",
            "Tested with dotnet-11 and google-gemini/gemini-cli v2.4.1.",
            now));

        var results = await _repository.SearchAsync(query);

        Assert.Single(results);
        Assert.Equal("rel:gemini-cli", results[0].Id);
    }

    [Fact]
    public async Task SearchAndGetRecent_FilterByKindAndSinceDaysAndRespectLimit()
    {
        var now = DateTimeOffset.UtcNow;
        await _repository.UpsertBatchAsync([
            new KnowledgeDocument("hn:recent", "hn", "MCP Server Guide", "https://example.com/hn", now.AddDays(-1), "HN MCP guide", "mcp", "body", now),
            new KnowledgeDocument("note:recent", "note", "MCP Local ADR", null, now.AddDays(-2), "Note MCP ADR", "mcp,adr", "body", now),
            new KnowledgeDocument("hn:old", "hn", "MCP Legacy Article", "https://example.com/old", now.AddDays(-20), "Old HN MCP article", "mcp", "body", now)
        ]);

        var onlyNotes = await _repository.SearchAsync("MCP", kind: "note", limit: 5);
        Assert.Single(onlyNotes);
        Assert.Equal("note:recent", onlyNotes[0].Id);

        var recentHn = await _repository.GetRecentAsync(kind: "hn", sinceDays: 7, limit: 10);
        Assert.Single(recentHn);
        Assert.Equal("hn:recent", recentHn[0].Id);

        var allRecent = await _repository.GetRecentAsync(kind: null, sinceDays: 7, limit: 10);
        Assert.Equal(2, allRecent.Count);
        Assert.Equal("hn:recent", allRecent[0].Id);
    }
}
