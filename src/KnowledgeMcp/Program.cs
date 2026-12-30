using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using KnowledgeMcp;
using KnowledgeMcp.Cli;
using KnowledgeMcp.Collectors;
using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Eval;
using KnowledgeMcp.Indexing;
using KnowledgeMcp.Ingestion;
using KnowledgeMcp.Maintenance;
using KnowledgeMcp.Mcp;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Serialization;
using KnowledgeMcp.Storage;
using KnowledgeMcp.Sync;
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
    "import" or "import-notes" => await RunImportAsync(parsed),
    "export-notes" => await RunExportNotesAsync(parsed.DbPath, parsed.TargetDirectory, !parsed.NotesOnly),
    "export-mirror" => await RunExportMirrorAsync(parsed.DbPath, parsed.TargetDirectory),
    "consolidate" => await RunConsolidateCliAsync(parsed),
    "embed" => await RunEmbedAsync(parsed.DbPath, parsed.Reindex),
    "remember" => await RunRememberCliAsync(parsed),
    "eval" => await RunEvalCliAsync(parsed),
    "sync" => await RunSyncCliAsync(parsed),
    "setup" => await RunSetupCommandAsync(parsed),
    "doctor" => await RunDoctorCommandAsync(parsed),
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

static async Task<int> RunImportAsync(ParsedCli parsed)
{
    Console.OutputEncoding = Encoding.UTF8;
    var targetPath = parsed.TargetDirectory;
    if (string.IsNullOrWhiteSpace(targetPath))
    {
        Console.Error.WriteLine("Missing file or directory path. Usage: KnowledgeMcp import <file-or-dir> [--ocr] [--vision] [--vision-model <name>] [--include-images] [--md-only] [--prune] [--force] [--no-embed] [--db <path>]");
        return 1;
    }

    var fullTarget = Path.GetFullPath(targetPath);
    var isDirectory = Directory.Exists(fullTarget);
    if (!isDirectory && !File.Exists(fullTarget))
    {
        Console.Error.WriteLine($"Path not found: {targetPath}");
        return 1;
    }

    using var db = KnowledgeDb.Initialize(parsed.DbPath);
    var repository = new KnowledgeRepository(db);

    var existingNotes = parsed.Force ? null : await repository.GetNoteSourceMetadataAsync();
    var existingHashes = parsed.Force ? [] : await repository.GetContentHashesAsync();

    var imageMode = parsed.Vision
        ? ImageImportMode.Vision
        : parsed.Ocr
            ? ImageImportMode.Ocr
            : parsed.IncludeImages
                ? ImageImportMode.MetadataOnly
                : ImageImportMode.Skip;

    var importResult = await DocumentImporter.ImportPathAsync(
        fullTarget,
        new DocumentImportOptions(
            MarkdownOnly: parsed.MarkdownOnly,
            ImageMode: imageMode,
            VisionModel: parsed.VisionModel,
            Force: parsed.Force,
            ExistingNotes: existingNotes));

    var changedDocs = new List<KnowledgeDocument>(importResult.Documents.Count);
    var skippedUnchanged = importResult.SkippedUnchangedPreCheck;

    foreach (var doc in importResult.Documents)
    {
        var hash = TextFormatting.ComputeContentHash(doc.Title, doc.Tags, doc.BodyMd);
        if (!parsed.Force && existingHashes.TryGetValue(doc.Id, out var prevHash) && string.Equals(prevHash, hash, StringComparison.Ordinal))
        {
            skippedUnchanged++;
            continue;
        }

        changedDocs.Add(doc);
    }

    if (changedDocs.Count > 0)
    {
        await repository.UpsertBatchAsync(changedDocs);
        if (!parsed.NoEmbed)
        {
            await EmbedBatchAsync(
                db,
                changedDocs,
                static d => d.Id,
                LocalOnnxEmbeddingProvider.BuildDocumentEmbeddingText,
                (batch, ct) => repository.UpsertVectorBatchAsync(batch, ct));
        }
    }

    var pruned = 0;
    if (parsed.Prune)
    {
        if (!isDirectory)
        {
            Console.Error.WriteLine("[Import] Ignoring --prune because target is a single file.");
        }
        else
        {
            var rootUriPrefix = new Uri(fullTarget.EndsWith(Path.DirectorySeparatorChar) ? fullTarget : fullTarget + Path.DirectorySeparatorChar).AbsoluteUri;
            var allNotes = await repository.GetAllNotesAsync();
            var toDelete = allNotes
                .Where(n => !string.IsNullOrEmpty(n.SourceUrl)
                    && n.SourceUrl.StartsWith(rootUriPrefix, StringComparison.OrdinalIgnoreCase)
                    && !importResult.ActiveDiskIds.Contains(n.Id))
                .Select(static n => n.Id)
                .ToArray();

            if (toDelete.Length > 0)
            {
                pruned = await repository.DeleteDocumentsByIdsAsync(toDelete);
            }
        }
    }

    var totalCount = await repository.CountAsync();
    var vecCount = await repository.VectorCountAsync();
    var imgHint = importResult.SkippedImages > 0
        ? $", skipped_images={importResult.SkippedImages} (pass --ocr for built-in OS OCR, --vision for local Ollama vision, or --include-images for metadata)"
        : string.Empty;
    var visionInfo = importResult.VisionIndexed > 0 ? $", vision={importResult.VisionIndexed}" : string.Empty;
    var ocrInfo = importResult.OcrIndexed > 0 ? $", ocr={importResult.OcrIndexed}" : string.Empty;
    var unsupportedInfo = importResult.SkippedUnsupported > 0 ? $", skipped_unsupported={importResult.SkippedUnsupported}" : string.Empty;
    var failedInfo = importResult.FailedFiles > 0 ? $", failed={importResult.FailedFiles}" : string.Empty;

    Console.WriteLine($"[Import] imported={changedDocs.Count}, skipped_unchanged={skippedUnchanged}{visionInfo}{ocrInfo}{imgHint}{unsupportedInfo}{failedInfo}, pruned={pruned}, db_total={totalCount}, vectors={vecCount}, target={fullTarget}, db={db.DbPath}");
    return !isDirectory && importResult.FailedFiles > 0 && changedDocs.Count == 0 ? 1 : 0;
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
        static m => LocalOnnxEmbeddingProvider.BuildMemoryEmbeddingText(m.Project, m.Category, m.Fact),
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

static async Task<int> RunRememberCliAsync(ParsedCli parsed)
{
    Console.InputEncoding = Encoding.UTF8;
    Console.OutputEncoding = Encoding.UTF8;
    using var db = KnowledgeDb.Initialize(parsed.DbPath);
    var memoryRepository = new MemoryRepository(db);
    using var embedder = parsed.NoEmbed ? null : TryCreateLocalEmbedder(db);

    List<CliRememberItem> items;
    if (parsed.BatchJson)
    {
        string rawJson;
        if (parsed.ReadStdin || Console.IsInputRedirected)
        {
            using var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            rawJson = await reader.ReadToEndAsync();
        }
        else if (!string.IsNullOrWhiteSpace(parsed.Fact))
        {
            rawJson = parsed.Fact;
        }
        else
        {
            Console.Error.WriteLine("Missing JSON payload. Pipe a JSON array via stdin with '--batch-json --stdin'.");
            return 1;
        }

        try
        {
            items = RememberCliService.ParseBatchJson(rawJson);
        }
        catch (JsonException ex)
        {
            Console.Error.WriteLine($"Invalid --batch-json payload: {ex.Message}");
            return 1;
        }
    }
    else
    {
        var factText = parsed.Fact;
        if (string.IsNullOrWhiteSpace(factText) && (parsed.ReadStdin || Console.IsInputRedirected))
        {
            using var reader = new StreamReader(Console.OpenStandardInput(), Encoding.UTF8, detectEncodingFromByteOrderMarks: true, leaveOpen: true);
            factText = (await reader.ReadToEndAsync()).Trim();
        }

        if (string.IsNullOrWhiteSpace(factText))
        {
            Console.Error.WriteLine("Missing memory fact. Pass '--fact <text>' or '--stdin'.");
            return 1;
        }

        items =
        [
            new CliRememberItem(
                Fact: factText,
                Category: parsed.Category ?? "checkpoint",
                Project: parsed.Project,
                Slot: parsed.Slot,
                TtlDays: parsed.TtlDays,
                RelatedFiles: parsed.RelatedFiles)
        ];
    }

    var result = await RememberCliService.ExecuteBatchAsync(
        memoryRepository,
        items,
        defaultProject: parsed.Project,
        embeddingProvider: embedder);

    Console.WriteLine(RememberCliService.SerializeResult(result));
    return result.SavedIds.Count > 0 || items.Count == 0 ? 0 : 1;
}

static async Task<int> RunEvalCliAsync(ParsedCli parsed)
{
    Console.OutputEncoding = Encoding.UTF8;
    var report = await EvalHarness.RunAsync(embeddingProvider: null, topK: EvalHarness.DefaultTopK);
    if (parsed.JsonOutput)
    {
        Console.WriteLine(EvalHarness.SerializeJson(report));
    }
    else
    {
        Console.WriteLine($"[Eval] version={report.Version}, topK={report.TopK}, queries={report.TotalQueries}, recall@k={report.RecallAtK:P1}, mrr={report.Mrr:F3}, dup_guard={report.DuplicateGuardPassed}, contradiction={report.ContradictionFixturePassed}, banner={report.BannerBytes}B (~{report.BannerEstTokens} tok, ok={report.BannerWithinBudget}), passed={report.Passed}");
    }

    return report.Passed ? 0 : 1;
}

static async Task<int> RunSyncCliAsync(ParsedCli parsed)
{
    Console.OutputEncoding = Encoding.UTF8;
    var syncDir = parsed.SyncDir ?? parsed.TargetDirectory;
    if (string.IsNullOrWhiteSpace(syncDir))
    {
        Console.Error.WriteLine("Missing sync directory. Usage: KnowledgeMcp sync --dir <sync-dir> [--dry-run] [--json] [--no-embed] [--db <path>]");
        return 1;
    }

    using var db = KnowledgeDb.Initialize(parsed.DbPath);
    var passphrase = parsed.Passphrase
        ?? (!string.IsNullOrWhiteSpace(parsed.PassphraseEnv) ? Environment.GetEnvironmentVariable(parsed.PassphraseEnv) : null);
    var report = await OpLogSyncService.SyncAsync(db, syncDir, dryRun: parsed.DryRun, passphrase: passphrase);

    if (!parsed.DryRun && !parsed.NoEmbed && (report.Added > 0 || report.Updated > 0))
    {
        var docsRepo = new KnowledgeRepository(db);
        var memRepo = new MemoryRepository(db);
        await EmbedMissingVectorsAsync(db, docsRepo);
        var missingMems = await memRepo.GetMemoriesForEmbeddingAsync(onlyMissing: true);
        if (missingMems.Count > 0)
        {
            await EmbedBatchAsync(
                db,
                missingMems,
                static m => m.Id,
                static m => LocalOnnxEmbeddingProvider.BuildMemoryEmbeddingText(m.Project, m.Category, m.Fact),
                (batch, ct) => memRepo.UpsertMemoryVectorBatchAsync(batch, ct));
        }
    }

    if (parsed.JsonOutput)
    {
        Console.WriteLine(OpLogSyncService.SerializeReportJson(report));
    }
    else
    {
        Console.WriteLine($"[Sync] device={report.DeviceId}, dry_run={report.DryRun}, exported={report.ExportedOps}, added={report.Added}, updated={report.Updated}, deduped={report.Deduped}, tombstoned={report.Tombstoned}, stale={report.SkippedStale}, conflicts={report.Conflicts}, rejected_sec={report.RejectedSecurity}, dir={report.SyncDirectory}");
    }

    return 0;
}

static async Task<int> RunConsolidateCliAsync(ParsedCli parsed)
{
    Console.OutputEncoding = Encoding.UTF8;
    using var db = KnowledgeDb.Initialize(parsed.DbPath);
    var report = await ConsolidationService.RunAsync(db, dryRun: parsed.DryRun);
    if (parsed.JsonOutput)
    {
        Console.WriteLine(ConsolidationService.SerializeReportJson(report));
    }
    else
    {
        Console.WriteLine($"[Consolidate] dry_run={report.DryRun}, expired_archived={report.ExpiredArchived}, stale_files={report.StaleRelatedFilesFound}, orphan_doc_vecs={report.OrphanDocVectorsCleaned}, orphan_mem_vecs={report.OrphanMemoryVectorsCleaned}, duplicate_groups={report.DuplicateGroupsFound}");
    }

    return 0;
}

static async Task<int> RunExportMirrorAsync(string dbPath, string? targetDirectory)
{
    if (string.IsNullOrWhiteSpace(targetDirectory))
    {
        Console.Error.WriteLine("Missing output directory. Usage: KnowledgeMcp export-mirror <out-dir> [--db <path>]");
        return 1;
    }

    var rc = await RunExportNotesAsync(dbPath, targetDirectory, includeMemories: true);
    if (rc == 0)
    {
        var fullOut = Path.GetFullPath(targetDirectory);
        var sentinelPath = Path.Combine(fullOut, DocumentImporter.ReadOnlyMirrorSentinelFile);
        await File.WriteAllTextAsync(
            sentinelPath,
            "# READ-ONLY MIRROR\n\nGenerated by `KnowledgeMcp export-mirror`. SQLite is the single source of truth; reverse-import from this directory is disabled.\n",
            new UTF8Encoding(false));
    }

    return rc;
}

static async Task<int> RunDoctorCommandAsync(ParsedCli parsed)
{
    if (!string.IsNullOrWhiteSpace(parsed.SyncDir))
    {
        Console.OutputEncoding = Encoding.UTF8;
        using var db = KnowledgeDb.Initialize(parsed.DbPath);
        var passphrase = parsed.Passphrase
            ?? (!string.IsNullOrWhiteSpace(parsed.PassphraseEnv) ? Environment.GetEnvironmentVariable(parsed.PassphraseEnv) : null);
        var drift = await OpLogSyncService.CheckSyncDriftAsync(db, parsed.SyncDir, passphrase);
        if (parsed.JsonOutput)
        {
            Console.WriteLine(OpLogSyncService.SerializeDriftReportJson(drift));
        }
        else
        {
            var status = drift.InSync ? "IN_SYNC" : "DRIFT_DETECTED";
            Console.WriteLine($"[Doctor Sync] status={status}, device={drift.DeviceId}, state_hash={drift.LocalStateHash[..12]}, pending_export={drift.DryRunReport.ExportedOps}, pending_add={drift.DryRunReport.Added}, pending_update={drift.DryRunReport.Updated}, deduped={drift.DryRunReport.Deduped}, conflicts={drift.DryRunReport.Conflicts}");
        }

        return drift.InSync ? 0 : 2;
    }

    return await SetupService.RunDoctorAsync(parsed.DbPath, parsed.JsonOutput, parsed.RamMbOverride, parsed.Fix, parsed.Vacuum);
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
          KnowledgeMcp doctor [--db <path>] [--json] [--fix] [--vacuum] [--sync <sync-dir>] [--ram-mb <MB>]
          KnowledgeMcp collect [--db <path>]
          KnowledgeMcp import <file-or-dir> [--ocr] [--vision] [--vision-model <name>] [--include-images] [--md-only] [--prune] [--force] [--no-embed] [--db <path>]
          KnowledgeMcp import-notes <file-or-dir> [--ocr] [--vision] [--vision-model <name>] [--include-images] [--md-only] [--prune] [--force] [--no-embed] [--db <path>]
          KnowledgeMcp export-notes <out-dir> [--notes-only] [--db <path>]
          KnowledgeMcp export-mirror <out-dir> [--db <path>]
          KnowledgeMcp consolidate [--dry-run] [--json] [--db <path>]
          KnowledgeMcp embed [--db <path>] [--reindex]
          KnowledgeMcp eval [--json]
          KnowledgeMcp sync --dir <sync-dir> [--dry-run] [--json] [--no-embed] [--passphrase <secret> | --passphrase-env <VAR>] [--db <path>]
          KnowledgeMcp remember [--category <cat>] [--project <slug>] [--slot <slot>] [--ttl-days <N>] [--related-files <csv>] [--fact <text> | --stdin] [--batch-json] [--no-embed] [--db <path>]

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
    string? category = null;
    string? project = null;
    string? slot = null;
    string? relatedFiles = null;
    string? fact = null;
    int? ttlDays = null;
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
    var readStdin = false;
    var batchJson = false;
    var noEmbed = false;
    var vision = false;
    string? visionModel = null;
    var ocr = false;
    var includeImages = false;
    var markdownOnly = false;
    string? syncDir = null;
    string? passphrase = null;
    string? passphraseEnv = null;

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
            case "--stdin":
                readStdin = true;
                break;
            case "--batch-json":
                batchJson = true;
                break;
            case "--no-embed":
                noEmbed = true;
                break;
            case "--vision":
                vision = true;
                break;
            case "--ocr":
                ocr = true;
                break;
            case "--include-images":
                includeImages = true;
                break;
            case "--md-only":
                markdownOnly = true;
                break;
            case "--vision-model" when i + 1 < cliArgs.Length:
                visionModel = cliArgs[++i];
                vision = true;
                break;
            case "--dir" or "--sync" when i + 1 < cliArgs.Length:
                syncDir = cliArgs[++i];
                break;
            case "--passphrase" when i + 1 < cliArgs.Length:
                passphrase = cliArgs[++i];
                break;
            case "--passphrase-env" when i + 1 < cliArgs.Length:
                passphraseEnv = cliArgs[++i];
                break;
            case "--category" when i + 1 < cliArgs.Length:
                category = cliArgs[++i];
                break;
            case "--project" when i + 1 < cliArgs.Length:
                project = cliArgs[++i];
                break;
            case "--slot" when i + 1 < cliArgs.Length:
                slot = cliArgs[++i];
                break;
            case "--related-files" when i + 1 < cliArgs.Length:
                relatedFiles = cliArgs[++i];
                break;
            case "--fact" when i + 1 < cliArgs.Length:
                fact = cliArgs[++i];
                break;
            case "--ttl-days" when i + 1 < cliArgs.Length:
                if (int.TryParse(cliArgs[++i], out var ttlVal) && ttlVal >= 0)
                {
                    ttlDays = ttlVal;
                }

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
                else if (arg.StartsWith("--category=", StringComparison.Ordinal))
                {
                    category = arg["--category=".Length..];
                }
                else if (arg.StartsWith("--project=", StringComparison.Ordinal))
                {
                    project = arg["--project=".Length..];
                }
                else if (arg.StartsWith("--slot=", StringComparison.Ordinal))
                {
                    slot = arg["--slot=".Length..];
                }
                else if (arg.StartsWith("--related-files=", StringComparison.Ordinal))
                {
                    relatedFiles = arg["--related-files=".Length..];
                }
                else if (arg.StartsWith("--fact=", StringComparison.Ordinal))
                {
                    fact = arg["--fact=".Length..];
                }
                else if (arg.StartsWith("--ttl-days=", StringComparison.Ordinal)
                    && int.TryParse(arg["--ttl-days=".Length..], out var eqTtl) && eqTtl >= 0)
                {
                    ttlDays = eqTtl;
                }
                else if (arg.StartsWith("--vision-model=", StringComparison.Ordinal))
                {
                    visionModel = arg["--vision-model=".Length..];
                    vision = true;
                }
                else if (arg.StartsWith("--dir=", StringComparison.Ordinal))
                {
                    syncDir = arg["--dir=".Length..];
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

    return new ParsedCli(command, dbPath, targetDir, showHelp, reindex, skipModel, forceModel, noPlugin, dryRun, notesOnly, clients, jsonOutput, profile, ramMbOverride, fix, vacuum, prune, force, category, project, slot, relatedFiles, fact, ttlDays, readStdin, batchJson, noEmbed, vision, visionModel, includeImages, markdownOnly, ocr, syncDir, passphrase, passphraseEnv);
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
    bool Force,
    string? Category = null,
    string? Project = null,
    string? Slot = null,
    string? RelatedFiles = null,
    string? Fact = null,
    int? TtlDays = null,
    bool ReadStdin = false,
    bool BatchJson = false,
    bool NoEmbed = false,
    bool Vision = false,
    string? VisionModel = null,
    bool IncludeImages = false,
    bool MarkdownOnly = false,
    bool Ocr = false,
    string? SyncDir = null,
    string? Passphrase = null,
    string? PassphraseEnv = null);
