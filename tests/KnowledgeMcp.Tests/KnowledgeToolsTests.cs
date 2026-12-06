using System.Reflection;
using KnowledgeMcp.Mcp;
using KnowledgeMcp.Storage;
using ModelContextProtocol.Server;

namespace KnowledgeMcp.Tests;

public sealed class KnowledgeToolsTests : IDisposable
{
    private readonly string _tempDir;
    private readonly KnowledgeDb _db;
    private readonly KnowledgeRepository _repository;
    private readonly KnowledgeTools _tools;

    public KnowledgeToolsTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-tools-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _db = KnowledgeDb.Initialize(Path.Combine(_tempDir, "knowledge.sqlite"));
        _repository = new KnowledgeRepository(_db);
        _tools = new KnowledgeTools(_repository);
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
            // Ignore transient file lock in temp cleanup.
        }
    }

    [Fact]
    public async Task SearchTechRadar_ClampsLimitToTen_TruncatesSummaryTo240_AndExcludesBodyMd()
    {
        var now = DateTimeOffset.UtcNow;
        var longSummary = new string('가', 350);
        var docs = Enumerable.Range(1, 15).Select(i => new KnowledgeDocument(
            Id: $"trend:item-{i:D2}",
            Kind: "trend",
            Title: $"MCP 트렌드 항목 {i}",
            SourceUrl: $"https://example.com/{i}",
            PublishedAt: now.AddMinutes(-i),
            OneLineSummary: longSummary,
            Tags: "mcp,trend",
            BodyMd: $"매우 긴 본문 내용 #{i} - " + new string('본', 2000),
            CollectedAt: now)).ToArray();

        await _repository.UpsertBatchAsync(docs);

        var results = await _tools.SearchTechRadar(query: "트렌드", kind: "trend", limit: 50);

        Assert.Equal(10, results.Count);
        Assert.All(results, item =>
        {
            Assert.True(item.OneLineSummary.Length <= 240, $"Summary length was {item.OneLineSummary.Length}");
            Assert.EndsWith("...", item.OneLineSummary, StringComparison.Ordinal);
        });

        var minResults = await _tools.SearchTechRadar(query: "트렌드", kind: "trend", limit: 0);
        Assert.Single(minResults);

        Assert.Null(typeof(KnowledgeSummary).GetProperty("BodyMd"));
    }

    [Fact]
    public async Task GetItem_ReturnsFullMarkdownForExistingId_AndNotFoundForMissingId()
    {
        var now = DateTimeOffset.UtcNow;
        await _repository.UpsertAsync(new KnowledgeDocument(
            Id: "gh:heygen-com/hyperframes",
            Kind: "trend",
            Title: "HyperFrames",
            SourceUrl: "https://github.com/heygen-com/hyperframes",
            PublishedAt: now,
            OneLineSummary: "HTML/CSS 기반 결정론적 MP4 렌더러",
            Tags: "video,hyperframes",
            BodyMd: "# HyperFrames\n\nHeadless Chrome + FFmpeg 기반 렌더링 엔진.",
            CollectedAt: now));

        var found = await _tools.GetItem("gh:heygen-com/hyperframes");
        Assert.True(found.Found);
        Assert.Equal("HyperFrames", found.Title);
        Assert.Equal("https://github.com/heygen-com/hyperframes", found.SourceUrl);
        Assert.Contains("Headless Chrome + FFmpeg", found.BodyMd);

        var missing = await _tools.GetItem("gh:does-not/exist");
        Assert.False(missing.Found);
        Assert.Contains("Not found", missing.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task GetRecent_RespectsKindSinceDaysAndMaxLimit()
    {
        var now = DateTimeOffset.UtcNow;
        await _repository.UpsertBatchAsync([
            new KnowledgeDocument("rel:1", "release", "gemini-cli v1", "https://example.com/1", now.AddDays(-1), "최근 릴리스", "release", "body", now),
            new KnowledgeDocument("rel:old", "release", "gemini-cli v0", "https://example.com/0", now.AddDays(-15), "오래된 릴리스", "release", "body", now),
            new KnowledgeDocument("hn:1", "hn", "HN 글", "https://example.com/hn", now.AddHours(-3), "HN 요약", "hn", "body", now)
        ]);

        var recentReleases = await _tools.GetRecent(kind: "release", since_days: 7, limit: 25);

        Assert.Single(recentReleases);
        Assert.Equal("rel:1", recentReleases[0].Id);
    }

    [Fact]
    public async Task AddNote_PersistsDeterministicUnicodeSlug_AndGetArchitectureNoteFiltersOnlyNotes()
    {
        var now = DateTimeOffset.UtcNow;
        await _repository.UpsertAsync(new KnowledgeDocument(
            Id: "hn:999",
            Kind: "hn",
            Title: "SQLite FTS5 한국어 벤치마크",
            SourceUrl: "https://example.com/hn999",
            PublishedAt: now,
            OneLineSummary: "HN 게시글은 아키텍처 노트가 아닙니다.",
            Tags: "sqlite,hn",
            BodyMd: "SQLite FTS5 관련 HN 토론",
            CollectedAt: now));

        var added = await _tools.AddNote(
            title: "SQLite FTS5 한국어 결정",
            body_md: "# 결정\n\n한국어 조사 대응을 위해 trigram 토크나이저와 2글자 LIKE 폴백을 함께 사용합니다.",
            tags: "adr,sqlite,fts5");

        Assert.Equal("note:sqlite-fts5-한국어-결정", added.Id);
        Assert.True(added.OneLineSummary.Length <= 240);

        var notes = await _tools.GetArchitectureNote("한국어");

        Assert.Single(notes);
        Assert.Equal("note:sqlite-fts5-한국어-결정", notes[0].Id);
        Assert.Equal("note", notes[0].Kind);
    }

    [Fact]
    public void KnowledgeTools_ExposesExactFiveSnakeCaseMcpToolNames()
    {
        var toolNames = typeof(KnowledgeTools)
            .GetMethods(BindingFlags.Public | BindingFlags.Instance)
            .Select(m => m.GetCustomAttribute<McpServerToolAttribute>()?.Name)
            .Where(static name => !string.IsNullOrEmpty(name))
            .Select(static name => name!)
            .OrderBy(static name => name, StringComparer.Ordinal)
            .ToArray();

        Assert.Equal(
            ["add_note", "get_architecture_note", "get_item", "get_recent", "search_tech_radar"],
            toolNames);
    }

    [Fact]
    public async Task SearchTechRadarAndGetRecent_InvalidKind_ThrowsDescriptiveArgumentException()
    {
        var searchEx = await Assert.ThrowsAsync<ArgumentException>(
            () => _tools.SearchTechRadar("mcp", kind: "notes"));
        Assert.Contains("trend, hn, release, skill, note", searchEx.Message, StringComparison.Ordinal);

        var recentEx = await Assert.ThrowsAsync<ArgumentException>(
            () => _tools.GetRecent(kind: "invalid"));
        Assert.Contains("trend, hn, release, skill, note", recentEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task GetItem_BodyExceeding32000Chars_TruncatesWithNotice()
    {
        var now = DateTimeOffset.UtcNow;
        var hugeBody = new string('A', 40_000);
        await _repository.UpsertAsync(new KnowledgeDocument(
            Id: "rel:huge/changelog@v1",
            Kind: "release",
            Title: "Huge Changelog",
            SourceUrl: "https://example.com/huge",
            PublishedAt: now,
            OneLineSummary: "Huge release notes",
            Tags: "release",
            BodyMd: hugeBody,
            CollectedAt: now));

        var result = await _tools.GetItem("rel:huge/changelog@v1");

        Assert.True(result.Found);
        Assert.NotNull(result.BodyMd);
        Assert.Contains("[truncated", result.BodyMd, StringComparison.OrdinalIgnoreCase);
        Assert.True(result.BodyMd.Length < 32_100, $"Expected truncated length < 32100, actual: {result.BodyMd.Length}");
    }

    [Fact]
    public async Task GetItem_WithNoSection_ReturnsHeadingsTableOfContents_IgnoringCodeFences()
    {
        var now = DateTimeOffset.UtcNow;
        const string markdown = """
            # Release v2.0

            Intro paragraph.

            ## Breaking Changes

            Removed legacy `/v1/search`.

            ```bash
            ## not a real heading inside code fence
            ```

            ### Migration Steps

            Switch to `/v1.1/search`.

            ## Performance

            Improved indexing throughput by 2x.
            """;

        await _repository.UpsertAsync(new KnowledgeDocument(
            Id: "rel:sample@v2",
            Kind: "release",
            Title: "Release v2.0",
            SourceUrl: "https://example.com/v2",
            PublishedAt: now,
            OneLineSummary: "Release v2.0 summary",
            Tags: "release",
            BodyMd: markdown,
            CollectedAt: now));

        var full = await _tools.GetItem("rel:sample@v2");

        Assert.True(full.Found);
        Assert.NotNull(full.Headings);
        Assert.Equal(["Breaking Changes", "Migration Steps", "Performance"], full.Headings);
        Assert.Contains("Improved indexing throughput", full.BodyMd);
    }

    [Fact]
    public async Task GetItem_WithSection_ExtractsOnlyRequestedSectionAndHandlesMissingSection()
    {
        var now = DateTimeOffset.UtcNow;
        const string markdown = """
            # Release v2.0

            ## Breaking Changes

            Removed legacy `/v1/search`.

            ### Migration Steps

            Switch to `/v1.1/search`.

            ## Performance

            Improved indexing throughput by 2x.
            """;

        await _repository.UpsertAsync(new KnowledgeDocument(
            Id: "rel:sample-sec@v2",
            Kind: "release",
            Title: "Release v2.0",
            SourceUrl: "https://example.com/v2",
            PublishedAt: now,
            OneLineSummary: "Release v2.0 summary",
            Tags: "release",
            BodyMd: markdown,
            CollectedAt: now));

        var breaking = await _tools.GetItem("rel:sample-sec@v2", section: "breaking changes");
        Assert.True(breaking.Found);
        Assert.Contains("Removed legacy `/v1/search`.", breaking.BodyMd);
        Assert.Contains("### Migration Steps", breaking.BodyMd);
        Assert.DoesNotContain("Improved indexing throughput", breaking.BodyMd);
        Assert.Equal(["Breaking Changes", "Migration Steps", "Performance"], breaking.Headings);

        var perf = await _tools.GetItem("rel:sample-sec@v2", section: "Performance");
        Assert.True(perf.Found);
        Assert.Contains("Improved indexing throughput", perf.BodyMd);
        Assert.DoesNotContain("Removed legacy", perf.BodyMd);

        var missingSection = await _tools.GetItem("rel:sample-sec@v2", section: "NonExistent");
        Assert.True(missingSection.Found);
        Assert.Null(missingSection.BodyMd);
        Assert.Contains("Section 'NonExistent' not found", missingSection.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(["Breaking Changes", "Migration Steps", "Performance"], missingSection.Headings);
    }
}
