using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using KnowledgeMcp;
using KnowledgeMcp.Cli;
using KnowledgeMcp.Collectors;
using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Mcp;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Serialization;
using KnowledgeMcp.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;

var parsed = ParseArguments(args);

if (parsed.ShowHelp)
{
    PrintUsage();
    return 0;
}

return parsed.Command switch
{
    "serve" => await RunServeAsync(parsed.DbPath),
    "collect" => await RunCollectAsync(parsed.DbPath),
    "import-notes" => await RunImportNotesAsync(parsed.DbPath, parsed.TargetDirectory, parsed.Prune, parsed.Force),
    "export-notes" => await RunExportNotesAsync(parsed.DbPath, parsed.TargetDirectory, !parsed.NotesOnly),
    "embed" => await RunEmbedAsync(parsed.DbPath, parsed.Reindex),
    "setup" => await RunSetupCommandAsync(parsed),
    "doctor" => await SetupService.RunDoctorAsync(parsed.DbPath, parsed.JsonOutput, parsed.RamMbOverride, parsed.Fix, parsed.Vacuum),
    _ => UnknownCommand(parsed.Command)
};

static async Task<int> RunServeAsync(string dbPath)
{
    using var db = KnowledgeDb.Initialize(dbPath);
    var repository = new KnowledgeRepository(db);
    var memoryRepository = new MemoryRepository(db);
    using var embedder = TryCreateLocalEmbedder(db, usePersistentQueryCache: true);

    var builder = Host.CreateEmptyApplicationBuilder(settings: null);
    builder.Logging.AddConsole(options =>
    {
        options.LogToStandardErrorThreshold = LogLevel.Trace;
    });
    builder.Logging.SetMinimumLevel(LogLevel.Warning);

    var toolJsonOptions = new JsonSerializerOptions(McpJsonUtilities.DefaultOptions)
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };
    toolJsonOptions.TypeInfoResolverChain.Insert(0, KnowledgeJsonContext.Default);

    builder.Services.AddSingleton(db);
    builder.Services.AddSingleton(new ReadCache(db));
    builder.Services.AddSingleton(repository);
    builder.Services.AddSingleton(memoryRepository);
    if (embedder is not null)
    {
        builder.Services.AddSingleton<IEmbeddingProvider>(embedder);
    }

    builder.Services
        .AddMcpServer(options =>
        {
            options.ServerInfo = new Implementation
            {
                Name = "knowledge-mcp",
                Version = AppInfo.Version
            };
        })
        .WithStdioServerTransport()
        .WithTools<KnowledgeTools>(toolJsonOptions)
        .WithTools<MemoryTools>(toolJsonOptions)
        .WithPrompts<KnowledgePrompts>()
        .WithResources<KnowledgeResources>();

    var app = builder.Build();
    if (embedder is not null)
    {
        _ = WarmupEmbedderInBackgroundAsync(embedder, db);
    }

    await app.RunAsync();
    return 0;
}

static async Task WarmupEmbedderInBackgroundAsync(LocalOnnxEmbeddingProvider embedder, KnowledgeDb db)
{
    try
    {
        await Task.WhenAll(embedder.WarmupAsync(), db.VectorIndex.WarmupAsync());
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        Console.Error.WriteLine($"[Warmup] Local ONNX warmup warning: {ex.Message}");
    }
}

static async Task<int> RunCollectAsync(string dbPath)
{
    Console.OutputEncoding = Encoding.UTF8;
    using var db = KnowledgeDb.Initialize(dbPath);
    var repository = new KnowledgeRepository(db);

    using var http = CreateCollectorHttpClient();
    var allDocs = new List<KnowledgeDocument>();
    var succeededSources = 0;

    try
    {
        var hnDocs = await new HnAlgoliaCollector(http).CollectAsync();
        allDocs.AddRange(hnDocs);
        succeededSources++;
        Console.WriteLine($"[HN Algolia] collected {hnDocs.Count} items");
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        Console.Error.WriteLine($"[HN Algolia] failed: {ex.Message}");
    }

    try
    {
        var ghDocs = await new GitHubSearchCollector(http).CollectAsync(static msg => Console.Error.WriteLine($"[GitHub Search] {msg}"));
        allDocs.AddRange(ghDocs);
        succeededSources++;
        Console.WriteLine($"[GitHub Search] collected {ghDocs.Count} items");
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        Console.Error.WriteLine($"[GitHub Search] failed: {ex.Message}");
    }

    try
    {
        var releaseDocs = await new GitHubReleaseCollector(http).CollectAsync(static msg => Console.Error.WriteLine($"[GitHub Releases] {msg}"));
        allDocs.AddRange(releaseDocs);
        succeededSources++;
        Console.WriteLine($"[GitHub Releases] collected {releaseDocs.Count} items");
    }
    catch (Exception ex) when (ex is not OperationCanceledException)
    {
        Console.Error.WriteLine($"[GitHub Releases] failed: {ex.Message}");
    }

    if (allDocs.Count > 0)
    {
        await repository.UpsertBatchAsync(allDocs);
        await EmbedMissingVectorsAsync(db, repository);
    }

    var totalCount = await repository.CountAsync();
    var vecCount = await repository.VectorCountAsync();
    var byKind = await repository.CountByKindAsync();
    var breakdown = string.Join(", ", byKind.Select(static kv => $"{kv.Key}={kv.Value}"));

    Console.WriteLine($"[Summary] upserted={allDocs.Count}, db_total={totalCount}, vectors={vecCount} ({breakdown}), db={db.DbPath}");
    return succeededSources > 0 ? 0 : 1;
}

static async Task<int> RunImportNotesAsync(string dbPath, string? targetDirectory, bool prune, bool force)
{
    Console.OutputEncoding = Encoding.UTF8;
    if (string.IsNullOrWhiteSpace(targetDirectory))
    {
        Console.Error.WriteLine("Missing directory path. Usage: KnowledgeMcp import-notes <dir> [--prune] [--force] [--db <path>]");
        return 1;
    }

    using var db = KnowledgeDb.Initialize(dbPath);
    var repository = new KnowledgeRepository(db);

    var notes = await MarkdownNoteImporter.ImportDirectoryAsync(targetDirectory);
    var existingHashes = force ? [] : await repository.GetContentHashesAsync();

    var changedNotes = new List<KnowledgeDocument>(notes.Count);
    var skippedUnchanged = 0;
    var diskIds = new HashSet<string>(StringComparer.Ordinal);

    foreach (var note in notes)
    {
        diskIds.Add(note.Id);
        var hash = TextFormatting.ComputeContentHash(note.Title, note.Tags, note.BodyMd);
        if (!force && existingHashes.TryGetValue(note.Id, out var prevHash) && string.Equals(prevHash, hash, StringComparison.Ordinal))
        {
            skippedUnchanged++;
            continue;
        }

        changedNotes.Add(note);
    }

    if (changedNotes.Count > 0)
    {
        await repository.UpsertBatchAsync(changedNotes);
        await EmbedBatchAsync(
            db,
            changedNotes,
            static d => d.Id,
            LocalOnnxEmbeddingProvider.BuildDocumentEmbeddingText,
            (batch, ct) => repository.UpsertVectorBatchAsync(batch, ct));
    }

    var pruned = 0;
    if (prune)
    {
        var fullRoot = Path.GetFullPath(targetDirectory);
        var rootUriPrefix = new Uri(fullRoot.EndsWith(Path.DirectorySeparatorChar) ? fullRoot : fullRoot + Path.DirectorySeparatorChar).AbsoluteUri;
        var allNotes = await repository.GetAllNotesAsync();
        var toDelete = allNotes
            .Where(n => !string.IsNullOrEmpty(n.SourceUrl)
                && n.SourceUrl.StartsWith(rootUriPrefix, StringComparison.OrdinalIgnoreCase)
                && !diskIds.Contains(n.Id))
            .Select(static n => n.Id)
            .ToArray();

        if (toDelete.Length > 0)
        {
            pruned = await repository.DeleteDocumentsByIdsAsync(toDelete);
        }
    }

    var totalCount = await repository.CountAsync();
    var vecCount = await repository.VectorCountAsync();
    Console.WriteLine($"[Import Notes] imported={changedNotes.Count}, skipped_unchanged={skippedUnchanged}, pruned={pruned}, db_total={totalCount}, vectors={vecCount}, dir={Path.GetFullPath(targetDirectory)}, db={db.DbPath}");
    return 0;
}

static async Task<int> RunExportNotesAsync(string dbPath, string? targetDirectory, bool includeMemories)
{
    Console.OutputEncoding = Encoding.UTF8;
    if (string.IsNullOrWhiteSpace(targetDirectory))
    {
        Console.Error.WriteLine("Missing output directory. Usage: KnowledgeMcp export-notes <out-dir> [--notes-only] [--db <path>]");
        return 1;
    }

    using var db = KnowledgeDb.Initialize(dbPath);
    var docsRepo = new KnowledgeRepository(db);
    var memRepo = new MemoryRepository(db);
    var result = await MarkdownExporter.ExportAsync(docsRepo, memRepo, targetDirectory, includeMemories);
    Console.WriteLine($"[Export Notes] notes={result.NotesExported}, memories={result.MemoriesExported}, dir={result.OutputDirectory}");
    return 0;
}

static async Task<int> RunSetupCommandAsync(ParsedCli parsed)
{
    using var http = CreateDownloadHttpClient();
    return await SetupService.RunSetupAsync(
        dbPath: parsed.DbPath,
        skipModel: parsed.SkipModel,
        forceModel: parsed.ForceModel,
        installPlugin: !parsed.NoPlugin,
        clientsArg: parsed.Clients,
        dryRun: parsed.DryRun,
        httpClient: http,
        profile: parsed.Profile,
        ramMbOverride: parsed.RamMbOverride);
}

static HttpClient CreateDownloadHttpClient()
{
    var handler = new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(60)
    };
    return new HttpClient(handler, disposeHandler: true)
    {
        Timeout = TimeSpan.FromMinutes(10)
    };
}

static async Task<int> RunEmbedAsync(string dbPath, bool reindex)
{
    Console.OutputEncoding = Encoding.UTF8;
    using var db = KnowledgeDb.Initialize(dbPath);
    if (!db.VectorEnabled)
    {
        var vecLib = KnowledgeDb.GetNativeVecLibraryFileName();
        Console.Error.WriteLine($"sqlite-vec extension ({vecLib}) not found. Place {vecLib} next to the KnowledgeMcp binary.");
        return 1;
    }

    var modelDir = LocalOnnxEmbeddingProvider.ResolveDefaultModelDirectory();
    if (!LocalOnnxEmbeddingProvider.IsModelAvailable(modelDir))
    {
        Console.Error.WriteLine($"ONNX embedding model not found in '{modelDir}'.");
        return 1;
    }

    var repository = new KnowledgeRepository(db);
    var memoryRepository = new MemoryRepository(db);
    var targets = await repository.GetDocumentsForEmbeddingAsync(onlyMissing: !reindex);
    var embeddedDocs = await EmbedBatchAsync(
        db,
        targets,
        static d => d.Id,
        LocalOnnxEmbeddingProvider.BuildDocumentEmbeddingText,
        (batch, ct) => repository.UpsertVectorBatchAsync(batch, ct));

    var memoryTargets = await memoryRepository.GetMemoriesForEmbeddingAsync(onlyMissing: !reindex);
    var embeddedMemories = await EmbedBatchAsync(
        db,
        memoryTargets,
        static m => m.Id,
        static m => $"[{m.Project}/{m.Category}] {m.Fact}",
        (batch, ct) => memoryRepository.UpsertMemoryVectorBatchAsync(batch, ct));

    var totalDocs = await repository.CountAsync();
    var totalVectors = await repository.VectorCountAsync();
    var totalMemories = await memoryRepository.MemoryCountAsync();
    var totalMemoryVectors = await memoryRepository.MemoryVectorCountAsync();

    Console.WriteLine($"[Embed] docs={embeddedDocs} ({totalVectors}/{totalDocs}), memories={embeddedMemories} ({totalMemoryVectors}/{totalMemories}), reindex={reindex}, db={db.DbPath}");
    return 0;
}

static async Task EmbedMissingVectorsAsync(KnowledgeDb db, KnowledgeRepository repository)
{
    if (!db.VectorEnabled)
    {
        return;
    }

    var missing = await repository.GetDocumentsForEmbeddingAsync(onlyMissing: true);
    if (missing.Count == 0)
    {
        return;
    }

    await EmbedBatchAsync(
        db,
        missing,
        static d => d.Id,
        LocalOnnxEmbeddingProvider.BuildDocumentEmbeddingText,
        (batch, ct) => repository.UpsertVectorBatchAsync(batch, ct));
}

static async Task<int> EmbedBatchAsync<T>(
    KnowledgeDb db,
    IReadOnlyList<T> items,
    Func<T, string> idSelector,
    Func<T, string> textSelector,
    Func<IReadOnlyList<(string Id, ReadOnlyMemory<float> Embedding)>, CancellationToken, Task<int>> upsertBatchAsync,
    CancellationToken ct = default)
{
    if (items.Count == 0)
    {
        return 0;
    }

    using var embedder = TryCreateLocalEmbedder(db);
    if (embedder is null)
    {
        return 0;
    }

    var texts = new string[items.Count];
    for (var i = 0; i < items.Count; i++)
    {
        texts[i] = textSelector(items[i]);
    }

    var vectors = await embedder.EmbedPassagesAsync(texts, ct: ct);
    var batch = new List<(string Id, ReadOnlyMemory<float> Embedding)>(items.Count);
    for (var i = 0; i < items.Count; i++)
    {
        batch.Add((idSelector(items[i]), vectors[i]));
    }

    return await upsertBatchAsync(batch, ct);
}

static LocalOnnxEmbeddingProvider? TryCreateLocalEmbedder(KnowledgeDb db, bool usePersistentQueryCache = false)
{
    if (!db.VectorEnabled)
    {
        return null;
    }

    var modelDir = LocalOnnxEmbeddingProvider.ResolveDefaultModelDirectory();
    if (!LocalOnnxEmbeddingProvider.IsModelAvailable(modelDir))
    {
        return null;
    }

    string? qcachePath = null;
    if (usePersistentQueryCache && !string.Equals(db.DbPath, ":memory:", StringComparison.OrdinalIgnoreCase))
    {
        var dbDir = Path.GetDirectoryName(db.DbPath);
        if (!string.IsNullOrEmpty(dbDir))
        {
            qcachePath = Path.Combine(dbDir, "knowledge.qcache.sqlite");
        }
    }

    return new LocalOnnxEmbeddingProvider(modelDir, qcachePath);
}

static HttpClient CreateCollectorHttpClient()
{
    var handler = new SocketsHttpHandler
    {
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30)
    };
    var client = new HttpClient(handler, disposeHandler: true);
    client.Timeout = TimeSpan.FromSeconds(25);
    return client;
}

static int UnknownCommand(string? command)
{
    Console.Error.WriteLine($"Unknown command: '{command}'");
    PrintUsage();
    return 1;
}

static void PrintUsage()
{
    Console.WriteLine("""
        Usage:
          KnowledgeMcp serve [--db <path>]
          KnowledgeMcp setup [--db <path>] [--profile auto|fts5|e5-small] [--skip-model] [--force-model] [--no-plugin] [--clients detected|all|none|antigravity,claude,codex,gemini] [--dry-run] [--ram-mb <MB>]
          KnowledgeMcp doctor [--db <path>] [--json] [--fix] [--vacuum] [--ram-mb <MB>]
          KnowledgeMcp collect [--db <path>]
          KnowledgeMcp import-notes <dir> [--prune] [--force] [--db <path>]
          KnowledgeMcp export-notes <out-dir> [--notes-only] [--db <path>]
          KnowledgeMcp embed [--db <path>] [--reindex]

        Default DB path:
          ~/.knowledge-mcp/knowledge.sqlite (or KNOWLEDGE_MCP_DB env var)
        """);
}

static ParsedCli ParseArguments(string[] cliArgs)
{
    string? command = null;
    string? dbPath = null;
    string? targetDir = null;
    string? clients = null;
    string? profile = null;
    long? ramMbOverride = null;
    var showHelp = false;
    var reindex = false;
    var skipModel = false;
    var forceModel = false;
    var noPlugin = false;
    var dryRun = false;
    var notesOnly = false;
    var jsonOutput = false;
    var fix = false;
    var vacuum = false;
    var prune = false;
    var force = false;

    for (var i = 0; i < cliArgs.Length; i++)
    {
        var arg = cliArgs[i];
        switch (arg)
        {
            case "--help" or "-h":
                showHelp = true;
                break;
            case "--reindex":
                reindex = true;
                break;
            case "--skip-model":
                skipModel = true;
                break;
            case "--force-model":
                forceModel = true;
                break;
            case "--no-plugin":
                noPlugin = true;
                break;
            case "--dry-run":
                dryRun = true;
                break;
            case "--notes-only":
                notesOnly = true;
                break;
            case "--json":
                jsonOutput = true;
                break;
            case "--fix":
                fix = true;
                break;
            case "--vacuum":
                vacuum = true;
                break;
            case "--prune":
                prune = true;
                break;
            case "--force":
                force = true;
                break;
            case "--db" when i + 1 < cliArgs.Length:
                dbPath = cliArgs[++i];
                break;
            case "--clients" when i + 1 < cliArgs.Length:
                clients = cliArgs[++i];
                break;
            case "--profile" when i + 1 < cliArgs.Length:
                profile = cliArgs[++i];
                break;
            case "--ram-mb" when i + 1 < cliArgs.Length:
                if (long.TryParse(cliArgs[++i], out var ramVal) && ramVal > 0)
                {
                    ramMbOverride = ramVal;
                }

                break;
            default:
                if (arg.StartsWith("--db=", StringComparison.Ordinal))
                {
                    dbPath = arg["--db=".Length..];
                }
                else if (arg.StartsWith("--clients=", StringComparison.Ordinal))
                {
                    clients = arg["--clients=".Length..];
                }
                else if (arg.StartsWith("--profile=", StringComparison.Ordinal))
                {
                    profile = arg["--profile=".Length..];
                }
                else if (arg.StartsWith("--ram-mb=", StringComparison.Ordinal)
                    && long.TryParse(arg["--ram-mb=".Length..], out var eqRam) && eqRam > 0)
                {
                    ramMbOverride = eqRam;
                }
                else if (command is null)
                {
                    command = arg.ToLowerInvariant();
                }
                else if (targetDir is null)
                {
                    targetDir = arg;
                }

                break;
        }
    }

    if (command is null && !showHelp)
    {
        if (Console.IsInputRedirected)
        {
            command = "serve";
        }
        else
        {
            showHelp = true;
        }
    }

    dbPath ??= Environment.GetEnvironmentVariable("KNOWLEDGE_MCP_DB");
    if (string.IsNullOrWhiteSpace(dbPath))
    {
        dbPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".knowledge-mcp",
            "knowledge.sqlite");
    }

    return new ParsedCli(command, dbPath, targetDir, showHelp, reindex, skipModel, forceModel, noPlugin, dryRun, notesOnly, clients, jsonOutput, profile, ramMbOverride, fix, vacuum, prune, force);
}

internal sealed record ParsedCli(
    string? Command,
    string DbPath,
    string? TargetDirectory,
    bool ShowHelp,
    bool Reindex,
    bool SkipModel,
    bool ForceModel,
    bool NoPlugin,
    bool DryRun,
    bool NotesOnly,
    string? Clients,
    bool JsonOutput,
    string? Profile,
    long? RamMbOverride,
    bool Fix,
    bool Vacuum,
    bool Prune,
    bool Force);
