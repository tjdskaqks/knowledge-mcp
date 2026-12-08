using KnowledgeMcp.Cli;
using KnowledgeMcp.Collectors;
using KnowledgeMcp.Mcp;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Storage;
using Microsoft.Data.Sqlite;

namespace KnowledgeMcp.Tests;

public sealed class V2FeaturesTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public V2FeaturesTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-v2-{Guid.NewGuid():N}");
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
    public async Task SearchAndRecent_ReturnTokenEstimateAndHeadingsPreview_WithoutBodyMd()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var repo = new KnowledgeRepository(db);
        var tools = new KnowledgeTools(repo);
        var now = DateTimeOffset.UtcNow;

        const string body = """
            # Architecture Guide

            ## Storage Engine

            SQLite WAL + FTS5 trigram + sqlite-vec.

            ### Memory Separation

            Separate `agent_memories` from `knowledge_docs`.

            ## Performance

            Zero-allocation spans and source generators.
            """;

        await repo.UpsertAsync(new KnowledgeDocument(
            "note:arch-guide",
            "note",
            "Architecture Guide",
            null,
            now,
            "SQLite WAL + FTS5 + sqlite-vec overview",
            "adr,architecture",
            body,
            now));

        var results = await tools.SearchTechRadar("Architecture", kind: "note", limit: 5);
        Assert.Single(results);
        Assert.True(results[0].EstTokens > 20, $"Expected EstTokens > 20, got {results[0].EstTokens}");
        Assert.NotNull(results[0].Headings);
        Assert.Equal(["Storage Engine", "Memory Separation", "Performance"], results[0].Headings);

        var recent = await tools.GetRecent(kind: "note", since_days: 7, limit: 5);
        Assert.Single(recent);
        Assert.True(recent[0].EstTokens > 20);
        Assert.Equal(["Storage Engine", "Memory Separation", "Performance"], recent[0].Headings);
    }

    [Fact]
    public async Task GetItem_ExtractsUniqueWikiLinks_IgnoringCodeFences()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var repo = new KnowledgeRepository(db);
        var tools = new KnowledgeTools(repo);
        var now = DateTimeOffset.UtcNow;

        const string body = """
            # ADR Link Test

            Builds on [[note:adr-001]] and tracks [[mem:outdoor-pwa:checkpoint:active-goal]].
            Duplicate reference [[note:adr-001]] should appear once.

            ```markdown
            Ignore [[note:inside-code-fence]] here.
            ```
            """;

        await repo.UpsertAsync(new KnowledgeDocument(
            "note:adr-links",
            "note",
            "ADR Link Test",
            null,
            now,
            "WikiLink graph test",
            "adr",
            body,
            now));

        var item = await tools.GetItem("note:adr-links");
        Assert.True(item.Found);
        Assert.NotNull(item.LinkedIds);
        Assert.Equal(["note:adr-001", "mem:outdoor-pwa:checkpoint:active-goal"], item.LinkedIds);
    }

    [Fact]
    public async Task LegacySchema_MigratesRelatedFilesColumn_AndComputesIsStaleWhenFileChanges()
    {
        // Seed a legacy v1.1 database without related_files column
        var connStr = new SqliteConnectionStringBuilder
        {
            DataSource = _dbPath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Pooling = false
        }.ToString();

        await using (var rawConn = new SqliteConnection(connStr))
        {
            await rawConn.OpenAsync();
            await using var cmd = rawConn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE agent_memories (
                    id TEXT PRIMARY KEY,
                    project TEXT NOT NULL,
                    category TEXT NOT NULL,
                    fact TEXT NOT NULL,
                    created_at TEXT NOT NULL,
                    updated_at TEXT NOT NULL,
                    expires_at TEXT
                );
                INSERT INTO agent_memories (id, project, category, fact, created_at, updated_at, expires_at)
                VALUES ('mem:legacy1', 'app', 'decision', 'Legacy decision survives migration', '2026-12-01T00:00:00.000Z', '2026-12-01T00:00:00.000Z', NULL);
                """;
            await cmd.ExecuteNonQueryAsync();
        }

        using var db = KnowledgeDb.Initialize(_dbPath);
        var memRepo = new MemoryRepository(db);
        var tools = new MemoryTools(memRepo);

        var sourceFile = Path.Combine(_tempDir, "AuthService.cs");
        await File.WriteAllTextAsync(sourceFile, "// v1");
        File.SetLastWriteTimeUtc(sourceFile, DateTime.UtcNow.AddMinutes(-5));

        await tools.Remember(
            "Auth uses signed HTTP-only cookies.",
            "decision",
            project: "app",
            related_files: sourceFile);

        var freshContext = await tools.GetProjectContext("app");
        Assert.Equal(2, freshContext.ProjectDecisionsAndGotchas.Count);
        var tracked = Assert.Single(freshContext.ProjectDecisionsAndGotchas, m => m.RelatedFiles is not null);
        Assert.Equal(false, tracked.IsStale);

        // Touch the referenced file after memory updated_at -> IsStale becomes true
        File.SetLastWriteTimeUtc(sourceFile, DateTime.UtcNow.AddMinutes(2));

        var staleContext = await tools.GetProjectContext("app");
        var staleTracked = Assert.Single(staleContext.ProjectDecisionsAndGotchas, m => m.RelatedFiles is not null);
        Assert.Equal(true, staleTracked.IsStale);

        // Exact-fact duplicate merge without related_files preserves existing RelatedFiles
        var merged = await tools.Remember(
            "Auth uses signed HTTP-only cookies.",
            "decision",
            project: "app");
        Assert.Equal("merged_duplicate", merged.Status);
        Assert.Equal(sourceFile, merged.Memory.RelatedFiles);
    }

    [Fact]
    public async Task MarkdownExporter_ExportsNotesAndMemories_AndRoundTripsNotesViaImporter()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var docsRepo = new KnowledgeRepository(db);
        var memRepo = new MemoryRepository(db);
        var docTools = new KnowledgeTools(docsRepo);
        var memTools = new MemoryTools(memRepo);

        await docTools.AddNote("ADR Caching Policy", "# ADR Caching Policy\n\nUse SQLite WAL with 5s busy timeout.", "adr,sqlite");
        await memTools.Remember("Always run dotnet test before reporting done.", "preference", project: "global");
        await memTools.Remember("AirKorea free tier is 500 req/day.", "gotcha", project: "outdoor-pwa");

        var exportDir = Path.Combine(_tempDir, "exported");
        var result = await MarkdownExporter.ExportAsync(docsRepo, memRepo, exportDir, includeMemories: true);

        Assert.Equal(1, result.NotesExported);
        Assert.Equal(2, result.MemoriesExported);
        Assert.True(File.Exists(Path.Combine(exportDir, "memories", "outdoor-pwa.md")));
        Assert.True(File.Exists(Path.Combine(exportDir, "memories", "global.md")));

        // Verify round-trip import of exported notes
        var reimported = await MarkdownNoteImporter.ImportDirectoryAsync(Path.Combine(exportDir, "notes"));
        Assert.Single(reimported);
        Assert.Contains("5s busy timeout", reimported[0].BodyMd);

        // Verify --notes-only omits memories directory
        var notesOnlyDir = Path.Combine(_tempDir, "exported-notes-only");
        var notesOnly = await MarkdownExporter.ExportAsync(docsRepo, memRepo, notesOnlyDir, includeMemories: false);
        Assert.Equal(1, notesOnly.NotesExported);
        Assert.Equal(0, notesOnly.MemoriesExported);
        Assert.False(Directory.Exists(Path.Combine(notesOnlyDir, "memories")));
    }

    [Fact]
    public async Task SetupService_MergesJsonAndCodexTomlIdempotently_AndDoctorReportsHealth()
    {
        const string existingJson = """
            {
              "mcpServers": {
                "other-server": {
                  "url": "http://127.0.0.1:9999/mcp"
                }
              }
            }
            """;

        var merged1 = SetupService.MergeJsonMcpConfig(existingJson, "/opt/KnowledgeMcp", "/opt/knowledge.sqlite", includeTrust: true);
        Assert.Contains("\"other-server\"", merged1);
        Assert.Contains("\"knowledge\"", merged1);
        Assert.Contains("\"trust\": true", merged1);

        var merged2 = SetupService.MergeJsonMcpConfig(merged1, "/opt/KnowledgeMcp", "/opt/knowledge.sqlite", includeTrust: true);
        Assert.Equal(merged1, merged2);

        const string existingToml = """
            model = "gpt-5.4"

            [mcp_servers.other]
            command = "echo"
            """;

        var toml1 = SetupService.MergeCodexTomlConfig(existingToml, "/opt/KnowledgeMcp", "/opt/knowledge.sqlite");
        Assert.Contains("[mcp_servers.other]", toml1);
        Assert.Contains("[mcp_servers.knowledge]", toml1);

        var toml2 = SetupService.MergeCodexTomlConfig(toml1, "/opt/KnowledgeMcp", "/opt/knowledge.sqlite");
        Assert.Equal(1, CountOccurrences(toml2, "[mcp_servers.knowledge]"));

        using var db = KnowledgeDb.Initialize(_dbPath);
        var doctor = await SetupService.InspectHealthAsync(db);
        Assert.True(doctor.DbOk);
        Assert.Equal(0, doctor.DocCount);
        Assert.Equal(0, doctor.MemoryCount);
    }

    private static int CountOccurrences(string text, string pattern)
    {
        var count = 0;
        var idx = 0;
        while ((idx = text.IndexOf(pattern, idx, StringComparison.Ordinal)) >= 0)
        {
            count++;
            idx += pattern.Length;
        }

        return count;
    }
}
