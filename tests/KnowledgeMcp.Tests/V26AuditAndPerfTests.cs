using KnowledgeMcp.Cli;
using KnowledgeMcp.Diagnostics;
using KnowledgeMcp.Mcp;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Security;
using KnowledgeMcp.Storage;
using ModelContextProtocol.Protocol;

namespace KnowledgeMcp.Tests;

public sealed class V26AuditAndPerfTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public V26AuditAndPerfTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-v26-{Guid.NewGuid():N}");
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
    public void RankFusion_FuseManyAndMergeUnique_PreserveOrderAndDeduplicate()
    {
        IReadOnlyList<IReadOnlyList<(string Id, string Label)>> lists =
        [
            [("doc:a", "A"), ("doc:b", "B")],
            [("doc:b", "B"), ("doc:c", "C")],
            [("doc:c", "C"), ("doc:b", "B")]
        ];

        var fused = RankFusion.FuseMany(
            lists,
            idSelector: static x => x.Id,
            tieBreakDescSelector: static x => x.Id,
            limit: 3);

        Assert.Equal(3, fused.Count);
        Assert.Equal("B", fused[0].Label); // Appears in all 3 lists
        Assert.Equal("C", fused[1].Label); // Appears in 2 lists

        var merged = RankFusion.MergeUnique(
            ["a", "b"],
            ["b", "c", "d"],
            static x => x,
            limit: 3);
        Assert.Equal(["a", "b", "c"], merged);
    }

    [Fact]
    public async Task ReadCache_TargetedEvictionRetainsHotKeys_AndPreventsStaleOverwrite()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var cache = new ReadCache(db, TimeSpan.FromSeconds(60), capacity: 16);

        // Fill capacity with 16 items; then add a 17th to trigger oldest-25% eviction (4 removed, 12+ retained)
        for (var i = 0; i < 16; i++)
        {
            var idx = i;
            await cache.GetOrAddAsync($"k:{idx}", _ => Task.FromResult(idx));
        }

        await cache.GetOrAddAsync("k:16", _ => Task.FromResult(16));
        var statsAfterEvict = cache.GetStats();
        Assert.InRange(statsAfterEvict.EntryCount, 12, 16); // Did NOT wipe entire cache

        // Stale-gen overwrite guard: slow reader at gen=0 must not overwrite entry already stored at gen=1
        long fakeGen = 0;
        var slowStarted = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSlow = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var slowTask = cache.GetOrAddAsync(
            "race:key",
            async _ =>
            {
                slowStarted.SetResult();
                await releaseSlow.Task;
                return "stale-value";
            },
            writeGenProvider: () => Volatile.Read(ref fakeGen)).AsTask();

        await slowStarted.Task;
        Volatile.Write(ref fakeGen, 1);

        var fastValue = await cache.GetOrAddAsync(
            "race:key",
            _ => Task.FromResult("fresh-value"),
            writeGenProvider: () => Volatile.Read(ref fakeGen));
        Assert.Equal("fresh-value", fastValue);

        releaseSlow.SetResult();
        await slowTask;

        // Subsequent read at gen=1 MUST still see "fresh-value"
        var afterRace = await cache.GetOrAddAsync(
            "race:key",
            _ => Task.FromResult("should-not-run"),
            writeGenProvider: () => Volatile.Read(ref fakeGen));
        Assert.Equal("fresh-value", afterRace);
    }

    [Fact]
    public async Task DualWriteGen_RememberDoesNotBumpDocWriteGen_OrInvalidateDocCache()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var knowledgeRepo = new KnowledgeRepository(db);
        var memoryRepo = new MemoryRepository(db);
        var cache = new ReadCache(db);
        var knowledgeTools = new KnowledgeTools(knowledgeRepo, cache: cache);

        var now = DateTimeOffset.UtcNow;
        await knowledgeRepo.UpsertAsync(new KnowledgeDocument(
            Id: "note:dual-gen",
            Kind: "note",
            Title: "Dual Gen Test",
            SourceUrl: null,
            PublishedAt: now,
            OneLineSummary: "Verifies table-scoped write_gen invalidation.",
            Tags: "cache,perf",
            BodyMd: "# Dual Gen\n\nBody text for cache test.",
            CollectedAt: now));

        var docGenBefore = db.GetDocWriteGenerationFast();
        var memGenBefore = db.GetMemWriteGenerationFast();

        // Populate doc read cache
        var firstSearch = await knowledgeTools.SearchTechRadar("Dual Gen");
        Assert.Single(firstSearch);
        var hitsBefore = cache.GetStats().Hits;

        // Writing a memory MUST bump mem_write_gen, NOT doc_write_gen
        await memoryRepo.RememberAsync("Keep doc cache warm during remember()", "decision", "knowledge-mcp");

        Assert.Equal(docGenBefore, db.GetDocWriteGenerationFast());
        Assert.True(db.GetMemWriteGenerationFast() > memGenBefore);

        // Doc cache MUST still hit!
        var secondSearch = await knowledgeTools.SearchTechRadar("Dual Gen");
        Assert.Single(secondSearch);
        Assert.Equal(hitsBefore + 1, cache.GetStats().Hits);
    }

    [Fact]
    public void ContentSecurityGuard_UnclosedTags_InvisibleSpoofing_AndSinglePassRedaction()
    {
        var unclosedGoal = ContentSecurityGuard.StripPrivateAndContextTags(
            "Safe prefix <solo_goal_state>leaked tail");
        Assert.Contains("Safe prefix", unclosedGoal);
        Assert.DoesNotContain("leaked tail", unclosedGoal);

        var unclosedClaudeMem = ContentSecurityGuard.StripPrivateAndContextTags(
            "Safe prefix <claude-mem-context>leaked tail");
        Assert.Contains("Safe prefix", unclosedClaudeMem);
        Assert.DoesNotContain("leaked tail", unclosedClaudeMem);

        Assert.True(ContentSecurityGuard.HasInvisibleSpoofingChars("normal\u200Etext"));
        Assert.True(ContentSecurityGuard.HasInvisibleSpoofingChars("normal\u200Ftext"));
        Assert.True(ContentSecurityGuard.IsOnlyRedactedPlaceholder("  [REDACTED] [REDACTED]  "));
        Assert.False(ContentSecurityGuard.IsOnlyRedactedPlaceholder("Safe [REDACTED] note"));
    }

    [Fact]
    public async Task KnowledgeTools_AuditFixes_CSharpHeadings_FromLine_BatchBacklinks_SinceDays_AndTags()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var repo = new KnowledgeRepository(db);
        var tools = new KnowledgeTools(repo);
        var now = DateTimeOffset.UtcNow;

        // 1. CommonMark heading keeps "## C#" intact and snippet matches "C#"
        await repo.UpsertAsync(new KnowledgeDocument(
            Id: "note:csharp-doc",
            Kind: "note",
            Title: "C# 14 Guide",
            SourceUrl: null,
            PublishedAt: now,
            OneLineSummary: "Covers C# 14 patterns.",
            Tags: "dotnet,csharp",
            BodyMd: "# Intro\n\n## C#\n\nModern C# primary constructors.\n\n## F#\n\nFunctional notes.",
            CollectedAt: now));

        await repo.UpsertAsync(new KnowledgeDocument(
            Id: "note:referrer",
            Kind: "note",
            Title: "Referrer Note",
            SourceUrl: null,
            PublishedAt: now,
            OneLineSummary: "Links to [[note:csharp-doc]].",
            Tags: "links",
            BodyMd: "See [[note:csharp-doc]] for details.",
            CollectedAt: now));

        var item = await tools.GetItem(id: "note:csharp-doc");
        Assert.True(item.Found);
        Assert.NotNull(item.Headings);
        Assert.Contains("C#", item.Headings!);
        Assert.Contains("F#", item.Headings!);

        var snippetItem = await tools.GetItem(id: "note:csharp-doc", query: "C#");
        Assert.Contains("C#", snippetItem.BodyMd ?? "");

        // 2. Out-of-range from_line returns empty BodyMd (NOT full body leak!) and int.MaxValue doesn't overflow
        var outOfRange = await tools.GetItem(id: "note:csharp-doc", from_line: 999, line_count: 10);
        Assert.True(outOfRange.Found);
        Assert.Equal(string.Empty, outOfRange.BodyMd);

        var maxLine = await tools.GetItem(id: "note:csharp-doc", from_line: int.MaxValue, line_count: 50);
        Assert.True(maxLine.Found);
        Assert.Equal(string.Empty, maxLine.BodyMd);

        // 3. Separator-only ids falls back to single id cleanly; batch ids returns accurate backlinks
        var sepFallback = await tools.GetItem(id: "note:csharp-doc", ids: " , , ");
        Assert.True(sepFallback.Found);
        Assert.Equal("note:csharp-doc", sepFallback.Id);

        var batch = await tools.GetItem(ids: "note:csharp-doc,note:referrer");
        Assert.True(batch.Found);
        Assert.NotNull(batch.Items);
        var csharpBatchItem = Assert.Single(batch.Items!, x => x.Id == "note:csharp-doc");
        Assert.NotNull(csharpBatchItem.Backlinks);
        Assert.Contains("note:referrer", csharpBatchItem.Backlinks!);

        // 4. Primary query preserved first even when 5 queries[] are passed
        var multi = await tools.SearchTechRadar(
            query: "C#",
            queries: ["nonexistent1", "nonexistent2", "nonexistent3", "nonexistent4", "nonexistent5"]);
        Assert.Contains(multi, r => r.Id == "note:csharp-doc");

        // 5. get_recent(since_days: int.MaxValue) clamps without ArgumentOutOfRangeException
        var recent = await tools.GetRecent(since_days: int.MaxValue, limit: 10);
        Assert.NotEmpty(recent);

        // 6. get_architecture_note() works with default empty topic
        var arch = await tools.GetArchitectureNote();
        Assert.NotNull(arch);

        // 7. add_note rejects secret in tags with exact paramName == "tags"
        var fakeSecret = "sk_live_" + "51AbCdEfGhIjKlMnOpQrStUvWxYz0123";
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            tools.AddNote(title: "Clean Title", body_md: "Clean body.", tags: $"ok,{fakeSecret}"));
        Assert.Equal("tags", ex.ParamName);

        // 8. KnowledgePrompts.CaptureDecision handles null summary without NRE
        var prompt = KnowledgePrompts.CaptureDecision("demo", null!);
        var textBlock = Assert.IsType<TextContentBlock>(prompt.Content);
        Assert.Contains("demo", textBlock.Text);
    }

    [Fact]
    public async Task MemoryAndCli_AuditFixes_StatusMapping_TtlBounds_EmptyRecall_Dates_AndUnionAllContext()
    {
        using var db = KnowledgeDb.Initialize(_dbPath);
        var repo = new MemoryRepository(db);
        var tools = new MemoryTools(repo);

        // 1. Negative ttl_days throws ArgumentOutOfRangeException; huge ttl_days clamps cleanly
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() =>
            repo.RememberAsync("Bad TTL", "decision", "demo", ttlDays: -5));
        var hugeTtl = await repo.RememberAsync("Huge TTL clamped cleanly.", "decision", "demo", ttlDays: 999_999);
        Assert.Equal("created", hugeTtl.Status);

        // 2. RememberCliService accurately distinguishes Created, Merged, and Superseded
        var batch1 = RememberCliService.ParseBatchJson(
            """
            [
              {"category":"decision","fact":"Use dual write_gen counters.","slot":"cache-arch","ttl_days":14},
              {"category":"gotcha","fact":"Exact duplicate fact test."}
            ]
            """);
        var res1 = await RememberCliService.ExecuteBatchAsync(repo, batch1, defaultProject: "demo");
        Assert.Equal(2, res1.Created);
        Assert.Equal(0, res1.Merged);
        Assert.Equal(0, res1.Superseded);

        var batch2 = RememberCliService.ParseBatchJson(
            """
            [
              {"category":"decision","fact":"Updated dual write_gen counters v2.","slot":"cache-arch","ttl_days":14},
              {"category":"gotcha","fact":"Exact duplicate fact test."}
            ]
            """);
        var res2 = await RememberCliService.ExecuteBatchAsync(repo, batch2, defaultProject: "demo");
        Assert.Equal(0, res2.Created);
        Assert.Equal(1, res2.Merged);
        Assert.Equal(1, res2.Superseded);

        // 3. FindExactFactAsync does NOT overwrite slot/category when another category has same fact text
        var slotRes = await repo.RememberAsync("Shared text", "checkpoint", "demo", slot: "s1", ttlDays: 7);
        var diffCat = await repo.RememberAsync("Shared text", "decision", "demo", ttlDays: 0);
        Assert.NotEqual(slotRes.Memory.Id, diffCat.Memory.Id);

        // 4. Empty-query filtered recall & around_id="auto" via MemoryTools
        var filtered = await repo.RecallAsync("", queryEmbedding: null, project: "demo", category: "gotcha", limit: 5);
        Assert.Contains(filtered, m => m.Fact == "Exact duplicate fact test.");

        var autoTimeline = await tools.Recall(query: "", project: "demo", around_id: "auto", limit: 5);
        Assert.NotEmpty(autoTimeline);

        // 5. Date bounds canonicalize timezone offsets and reject garbage dates
        var tzResults = await repo.RecallAsync(
            "",
            queryEmbedding: null,
            project: "demo",
            dateStart: "2020-01-01T00:00:00+09:00",
            dateEnd: "2099-12-31T23:59:59+09:00");
        Assert.NotEmpty(tzResults);
        await Assert.ThrowsAsync<ArgumentException>(() =>
            repo.RecallAsync("", queryEmbedding: null, project: "demo", dateStart: "not-a-valid-date"));

        // 6. UNION ALL GetProjectContextAsync separates sections & restricts GlobalPreferences to preference
        await repo.RememberAsync("Prefer Korean explanations.", "preference", "global");
        await repo.RememberAsync("Global non-preference decision.", "decision", "global");

        var ctx = await repo.GetProjectContextAsync("demo", limitPerSection: 5);
        Assert.NotEmpty(ctx.ActiveCheckpoints);
        Assert.NotEmpty(ctx.ProjectDecisionsAndGotchas);
        Assert.Contains(ctx.ProjectDecisionsAndGotchas, d => d.Category == "decision");
        Assert.Contains(ctx.ProjectDecisionsAndGotchas, g => g.Category == "gotcha");
        Assert.Contains(ctx.GlobalPreferences, g => g.Fact.Contains("Prefer Korean"));
        Assert.DoesNotContain(ctx.GlobalPreferences, g => g.Fact.Contains("Global non-preference"));
    }

    [Fact]
    public void HardwareProbe_PrioritizesQwen35_4b_AndExcludesEmbeddingOnlyModels()
    {
        var fakeBinDir = Path.Combine(_tempDir, "fake-ollama");
        Directory.CreateDirectory(fakeBinDir);

        var scriptPath = Path.Combine(fakeBinDir, OperatingSystem.IsWindows() ? "ollama.cmd" : "ollama");
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(
                scriptPath,
                "@echo off\r\n" +
                "echo NAME                      ID              SIZE      MODIFIED\r\n" +
                "echo nomic-embed-text:latest   111111111111    274 MB    1 day ago\r\n" +
                "echo bge-m3:latest             222222222222    1.2 GB    1 day ago\r\n" +
                "echo qwen3-embedding:0.6b      333333333333    639 MB    1 day ago\r\n" +
                "echo qwen2.5:3b                444444444444    1.9 GB    1 day ago\r\n" +
                "echo qwen3.5:4b                555555555555    3.4 GB    1 hour ago\r\n");
        }
        else
        {
            File.WriteAllText(
                scriptPath,
                "#!/bin/sh\n" +
                "cat <<'EOF'\n" +
                "NAME                      ID              SIZE      MODIFIED\n" +
                "nomic-embed-text:latest   111111111111    274 MB    1 day ago\n" +
                "bge-m3:latest             222222222222    1.2 GB    1 day ago\n" +
                "qwen3-embedding:0.6b      333333333333    639 MB    1 day ago\n" +
                "qwen2.5:3b                444444444444    1.9 GB    1 day ago\n" +
                "qwen3.5:4b                555555555555    3.4 GB    1 hour ago\n" +
                "EOF\n");
            File.SetUnixFileMode(scriptPath, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var info = HardwareProbe.DetectLocalLlm(availableRamMb: 18432, ollamaHostOverride: "", pathEnvOverride: fakeBinDir);
        Assert.True(info.Detected);
        Assert.Equal("qwen3.5:4b", info.RecommendedModel);

        // Embedding-only models must NOT be picked even if no chat model is installed
        var embedOnlyDir = Path.Combine(_tempDir, "embed-only-ollama");
        Directory.CreateDirectory(embedOnlyDir);
        var embedScript = Path.Combine(embedOnlyDir, OperatingSystem.IsWindows() ? "ollama.cmd" : "ollama");
        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(
                embedScript,
                "@echo off\r\n" +
                "echo NAME                      ID              SIZE      MODIFIED\r\n" +
                "echo nomic-embed-text:latest   111111111111    274 MB    1 day ago\r\n" +
                "echo qwen3-embedding:0.6b      333333333333    639 MB    1 day ago\r\n");
        }
        else
        {
            File.WriteAllText(
                embedScript,
                "#!/bin/sh\n" +
                "cat <<'EOF'\n" +
                "NAME                      ID              SIZE      MODIFIED\n" +
                "nomic-embed-text:latest   111111111111    274 MB    1 day ago\n" +
                "qwen3-embedding:0.6b      333333333333    639 MB    1 day ago\n" +
                "EOF\n");
            File.SetUnixFileMode(embedScript, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }

        var embedOnly = HardwareProbe.DetectLocalLlm(availableRamMb: 18432, ollamaHostOverride: "", pathEnvOverride: embedOnlyDir);
        Assert.True(embedOnly.Detected);
        Assert.Null(embedOnly.RecommendedModel);
        Assert.Contains("INSTALLED", embedOnly.StatusMessage);
        Assert.Contains("chat-capable", embedOnly.StatusMessage);
    }
}
