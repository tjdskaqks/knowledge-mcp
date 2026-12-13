using KnowledgeMcp.Mcp;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Tests;

public sealed class McpV21FeaturesTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public McpV21FeaturesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-v21-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "knowledge.sqlite");
    }

    public void Dispose()
    {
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
    public async Task DetailCompact_TrimsSummaryOmitsHeadingsAndTags_SharesCache_AndRejectsInvalidValues()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var repo = new KnowledgeRepository(db);
        var cache = new ReadCache(db);
        var tools = new KnowledgeTools(repo, embeddingProvider: null, cache: cache);

        var longParagraph = new string('A', 210) + " SQLite WAL compact test paragraph.";
        await tools.AddNote("Compact Detail ADR", $"# Compact Detail ADR\n\n## Section One\n{longParagraph}\n\n## Section Two\nMore text.", "adr,sqlite,perf");

        var standard = await tools.SearchTechRadar("Compact", detail: "standard");
        var stdItem = Assert.Single(standard);
        Assert.NotNull(stdItem.Headings);
        Assert.Equal("adr,sqlite,perf", stdItem.Tags);
        Assert.True(stdItem.OneLineSummary.Length > 120);

        // Compact shares the standard ReadCache entry (HitCount increments to 1!)
        var compact = await tools.SearchTechRadar("Compact", detail: "compact");
        var cmpItem = Assert.Single(compact);
        Assert.Equal(1, cache.HitCount);
        Assert.Null(cmpItem.Headings);
        Assert.Equal(string.Empty, cmpItem.Tags);
        Assert.True(cmpItem.OneLineSummary.Length <= 120);

        var recentCompact = await tools.GetRecent(since_days: 7, limit: 5, detail: "compact");
        Assert.Null(Assert.Single(recentCompact).Headings);
        Assert.Equal(string.Empty, recentCompact[0].Tags);

        var archCompact = await tools.GetArchitectureNote("Compact", detail: "compact");
        Assert.Null(Assert.Single(archCompact).Headings);

        await Assert.ThrowsAsync<ArgumentException>(() => tools.SearchTechRadar("Compact", detail: "verbose"));
    }

    [Fact]
    public async Task GetItem_MaxChars_ClampsTo500To32000_AndTruncatesBody()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var repo = new KnowledgeRepository(db);
        var tools = new KnowledgeTools(repo);

        var bigBody = "# Large Spec\n\n## Body\n" + new string('X', 2500);
        var added = await tools.AddNote("Large Spec", bigBody, "spec");

        // Clamped minimum 500 chars when caller passes 100
        var minTruncated = await tools.GetItem(added.Id, max_chars: 100);
        Assert.True(minTruncated.Found);
        Assert.Contains("[truncated: exceeded 500 chars]", minTruncated.BodyMd);
        Assert.StartsWith("# Large Spec", minTruncated.BodyMd);

        var midTruncated = await tools.GetItem(added.Id, max_chars: 800);
        Assert.Contains("[truncated: exceeded 800 chars]", midTruncated.BodyMd);

        var full = await tools.GetItem(added.Id, max_chars: 32000);
        Assert.DoesNotContain("[truncated:", full.BodyMd);
    }
}
