using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Mcp;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Storage;

var opts = ParseArgs(args);
Console.OutputEncoding = Encoding.UTF8;

var tempDir = Path.Combine(Path.GetTempPath(), $"knowledge-mcp-bench-{Guid.NewGuid():N}");
Directory.CreateDirectory(tempDir);
var dbPath = Path.Combine(tempDir, "bench.sqlite");

try
{
    var modelDir = LocalOnnxEmbeddingProvider.ResolveDefaultModelDirectory();
    var hasRealModel = !opts.FakeEmbeddings && LocalOnnxEmbeddingProvider.IsModelAvailable(modelDir);

    Console.WriteLine($"[Bench] docs={opts.Docs}, memories={opts.Memories}, iterations={opts.Iterations}, realOnnx={hasRealModel}");

    var corpus = GenerateCorpus(opts.Docs, opts.Memories);

    double embedThroughputDocsPerSec;
    double embed200ElapsedMs;
    bool vecEnabled;

    // Seed synthetic DB in a separate scope so cold_first_search_ms measures a fresh KnowledgeDb + provider + KnowledgeTools.
    using (var seedDb = KnowledgeDb.Initialize(dbPath))
    {
        vecEnabled = seedDb.VectorEnabled;
        Console.WriteLine($"[Bench] sqlite-vec loaded={vecEnabled}");

        var docsRepo = new KnowledgeRepository(seedDb);
        var memRepo = new MemoryRepository(seedDb);

        await docsRepo.UpsertBatchAsync(corpus.Docs);

        using var seedEmbedder = CreateEmbedder(hasRealModel, modelDir);

        // Measure embed throughput on 200 docs
        var throughputCount = Math.Min(200, corpus.Docs.Count);
        var swThroughput = Stopwatch.StartNew();
        var docVectors = new List<(string DocId, ReadOnlyMemory<float> Embedding)>(corpus.Docs.Count);
        var throughputSlice = corpus.Docs.Take(throughputCount).ToList();

        var firstBatchVecs = await EmbedDocumentsHelperAsync(seedEmbedder, throughputSlice);
        swThroughput.Stop();
        embed200ElapsedMs = swThroughput.Elapsed.TotalMilliseconds;
        embedThroughputDocsPerSec = throughputCount / Math.Max(0.001, swThroughput.Elapsed.TotalSeconds);

        for (var i = 0; i < throughputSlice.Count; i++)
        {
            docVectors.Add((throughputSlice[i].Id, firstBatchVecs[i]));
        }

        Console.WriteLine($"[Bench] embedded {throughputCount}/{corpus.Docs.Count} docs ({embedThroughputDocsPerSec:F1} docs/s)");

        if (corpus.Docs.Count > throughputCount)
        {
            var remainingDocs = corpus.Docs.Skip(throughputCount).ToList();
            const int chunkSize = 200;
            for (var offset = 0; offset < remainingDocs.Count; offset += chunkSize)
            {
                var chunk = remainingDocs.Skip(offset).Take(chunkSize).ToList();
                var vecs = await EmbedDocumentsHelperAsync(seedEmbedder, chunk);
                for (var i = 0; i < chunk.Count; i++)
                {
                    docVectors.Add((chunk[i].Id, vecs[i]));
                }

                Console.WriteLine($"[Bench] embedded {Math.Min(corpus.Docs.Count, throughputCount + offset + chunk.Count)}/{corpus.Docs.Count} docs");
            }
        }

        if (vecEnabled)
        {
            await docsRepo.UpsertVectorBatchAsync(docVectors);
        }

        // Seed memories (batch insert via RememberAsync without duplicate collisions)
        var memVecs = await EmbedMemoriesHelperAsync(seedEmbedder, corpus.Memories);
        for (var i = 0; i < corpus.Memories.Count; i++)
        {
            var m = corpus.Memories[i];
            await memRepo.RememberAsync(
                fact: m.Fact,
                category: m.Category,
                project: m.Project,
                embedding: vecEnabled ? memVecs[i] : null,
                slot: $"seed-{i}");
        }

        Console.WriteLine($"[Bench] seeded {corpus.Memories.Count} memories");
    }

    // 1. cold_first_search_ms: fresh KnowledgeDb + provider + KnowledgeTools -> first SearchTechRadar
    var swCold = Stopwatch.StartNew();
    using var db = KnowledgeDb.Initialize(dbPath);
    using var embedder = CreateEmbedder(hasRealModel, modelDir);
    var docsRepository = new KnowledgeRepository(db);
    var memoryRepository = new MemoryRepository(db);
    var readCache = new ReadCache(db);
    var docTools = new KnowledgeTools(docsRepository, embedder, cache: null);
    var lexicalOnlyTools = new KnowledgeTools(docsRepository, embeddingProvider: null, cache: null);
    var memTools = new MemoryTools(memoryRepository, embedder, cache: null);
    var cachedDocTools = new KnowledgeTools(docsRepository, embedder, cache: readCache);
    var cachedMemTools = new MemoryTools(memoryRepository, embedder, cache: readCache);

    var coldResults = await docTools.SearchTechRadar("SQLite WAL 하이브리드 검색", limit: 5);
    swCold.Stop();
    var coldFirstSearchMs = swCold.Elapsed.TotalMilliseconds;
    if (coldResults.Count == 0)
    {
        Console.Error.WriteLine("[Bench] Warning: cold_first_search returned 0 results");
    }

    var distinctQueries = BuildDistinctQueries(50);
    var shortQueries = new[] { "AI", "C#", "검색", "메모", "DB", "쿼리", "캐시", "로그" };
    var projects = new[] { "alpha-api", "beta-web", "gamma-cli", "delta-worker", "global" };
    var largeDocId = corpus.LargeDocIds[0];
    var repeatQuery = distinctQueries[0];

    // Warm single-pass primitives
    _ = await docTools.SearchTechRadar(repeatQuery, limit: 5);
    _ = await cachedDocTools.SearchTechRadar(repeatQuery, limit: 5);
    _ = await cachedDocTools.GetRecent(since_days: 30, limit: 10);
    _ = await cachedMemTools.Recall(repeatQuery, project: projects[0], limit: 5);
    _ = await cachedMemTools.GetProjectContext(projects[0], limit_per_section: 5);

    var repeatCount = Math.Max(1, opts.Repeat);
    var queryEmbedStats = await MeasureRepeatedMedianAsync(repeatCount, opts.Iterations, async (run, i) =>
    {
        var q = $"{distinctQueries[i % distinctQueries.Length]} probe-{run}-{i}";
        _ = await embedder.EmbedQueryAsync(q);
    });

    var searchHybridWarmStats = await MeasureRepeatedMedianAsync(repeatCount, opts.Iterations, async (run, i) =>
    {
        var q = distinctQueries[i % distinctQueries.Length];
        await docTools.SearchTechRadar(q, limit: 5);
    });

    var searchRepeatSameStats = await MeasureRepeatedMedianAsync(repeatCount, opts.Iterations, async (run, i) =>
    {
        await docTools.SearchTechRadar(repeatQuery, limit: 5);
    });

    var searchLexicalStats = await MeasureRepeatedMedianAsync(repeatCount, opts.Iterations, async (run, i) =>
    {
        var q = distinctQueries[i % distinctQueries.Length];
        await lexicalOnlyTools.SearchTechRadar(q, limit: 5);
    });

    var shortQueryStats = await MeasureRepeatedMedianAsync(repeatCount, opts.Iterations, async (run, i) =>
    {
        var q = shortQueries[i % shortQueries.Length];
        await lexicalOnlyTools.SearchTechRadar(q, limit: 5);
    });

    var getItem30KbStats = await MeasureRepeatedMedianAsync(repeatCount, opts.Iterations, async (run, i) =>
    {
        await docTools.GetItem(largeDocId);
    });

    var getRecentStats = await MeasureRepeatedMedianAsync(repeatCount, opts.Iterations, async (run, i) =>
    {
        await docTools.GetRecent(since_days: 30, limit: 10);
    });

    var recallStats = await MeasureRepeatedMedianAsync(repeatCount, opts.Iterations, async (run, i) =>
    {
        var q = distinctQueries[i % distinctQueries.Length];
        var proj = projects[i % projects.Length];
        await memTools.Recall(q, project: proj, limit: 5);
    });

    var contextStats = await MeasureRepeatedMedianAsync(repeatCount, opts.Iterations, async (run, i) =>
    {
        var proj = projects[i % (projects.Length - 1)];
        await memTools.GetProjectContext(proj, limit_per_section: 5);
    });

    // Cached repeat metrics (measured BEFORE remember writes so cache stays hot across reads)
    var searchCachedRepeatStats = await MeasureRepeatedMedianAsync(repeatCount, opts.Iterations, async (run, i) =>
    {
        await cachedDocTools.SearchTechRadar(repeatQuery, limit: 5);
    });

    var getRecentCachedStats = await MeasureRepeatedMedianAsync(repeatCount, opts.Iterations, async (run, i) =>
    {
        await cachedDocTools.GetRecent(since_days: 30, limit: 10);
    });

    var recallCachedStats = await MeasureRepeatedMedianAsync(repeatCount, opts.Iterations, async (run, i) =>
    {
        await cachedMemTools.Recall(repeatQuery, project: projects[0], limit: 5);
    });

    var contextCachedStats = await MeasureRepeatedMedianAsync(repeatCount, opts.Iterations, async (run, i) =>
    {
        await cachedMemTools.GetProjectContext(projects[0], limit_per_section: 5);
    });

    // 11. remember
    var rememberIterations = Math.Min(opts.Iterations, 60);
    var rememberStats = await MeasureRepeatedMedianAsync(repeatCount, rememberIterations, async (run, i) =>
    {
        var proj = projects[i % (projects.Length - 1)];
        _ = await memTools.Remember(
            fact: $"Bench checkpoint #{run}-{i}: SQLite WAL 트랜잭션 처리량과 캐시 적중률 검증 기록 {i}.",
            category: "checkpoint",
            project: proj,
            slot: $"bench-slot-{i % 10}");
    });

    // 12. open_connection (1000x avg µs)
    const int openConnIterations = 1000;
    var openConnUs = new double[openConnIterations];
    for (var i = 0; i < openConnIterations; i++)
    {
        var sw = Stopwatch.StartNew();
        using var conn = db.OpenConnection();
        sw.Stop();
        openConnUs[i] = sw.Elapsed.TotalMicroseconds;
    }

    var workingSetMb = Process.GetCurrentProcess().WorkingSet64 / (1024.0 * 1024.0);

    var report = new BenchReport(
        TimestampUtc: DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture),
        Docs: opts.Docs,
        Memories: opts.Memories,
        Iterations: opts.Iterations,
        Repeat: repeatCount,
        RealOnnx: hasRealModel,
        VecEnabled: vecEnabled,
        ColdFirstSearchMs: Math.Round(coldFirstSearchMs, 3),
        QueryEmbed: queryEmbedStats,
        SearchHybridWarm: searchHybridWarmStats,
        SearchRepeatSameQuery: searchRepeatSameStats,
        SearchLexicalOnly: searchLexicalStats,
        ShortQueryLike: shortQueryStats,
        GetItem30Kb: getItem30KbStats,
        GetRecent: getRecentStats,
        Recall: recallStats,
        GetProjectContext: contextStats,
        Remember: rememberStats,
        SearchCachedRepeat: searchCachedRepeatStats,
        GetRecentCached: getRecentCachedStats,
        RecallCached: recallCachedStats,
        ContextCached: contextCachedStats,
        OpenConnectionUs: Summarize(openConnUs),
        EmbedThroughputDocsPerSec: Math.Round(embedThroughputDocsPerSec, 2),
        Embed200ElapsedMs: Math.Round(embed200ElapsedMs, 1),
        WorkingSetMb: Math.Round(workingSetMb, 2));

    PrintTable(report);

    if (!string.IsNullOrWhiteSpace(opts.OutPath))
    {
        var fullOut = Path.GetFullPath(opts.OutPath);
        var outDir = Path.GetDirectoryName(fullOut);
        if (!string.IsNullOrEmpty(outDir))
        {
            Directory.CreateDirectory(outDir);
        }

        var json = JsonSerializer.Serialize(report, new JsonSerializerOptions
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
            Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
        });
        await File.WriteAllTextAsync(fullOut, json + "\n", new UTF8Encoding(false));
        Console.WriteLine($"[Bench] Wrote JSON report ({json.Length} bytes).");
    }
}
finally
{
    try
    {
        if (Directory.Exists(tempDir))
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }
    catch (IOException)
    {
        // Ignore transient cleanup race on Windows.
    }
}

static IDisposableEmbeddingProvider CreateEmbedder(bool hasRealModel, string modelDir)
    => hasRealModel
        ? new RealEmbeddingAdapter(new LocalOnnxEmbeddingProvider(modelDir))
        : new FakeEmbeddingProvider(42);

static async Task<float[][]> EmbedDocumentsHelperAsync(IDisposableEmbeddingProvider embedder, IReadOnlyList<KnowledgeDocument> docs)
{
    var texts = new string[docs.Count];
    for (var i = 0; i < docs.Count; i++)
    {
        texts[i] = LocalOnnxEmbeddingProvider.BuildDocumentEmbeddingText(docs[i]);
    }

    return await embedder.EmbedPassagesBulkAsync(texts);
}

static async Task<float[][]> EmbedMemoriesHelperAsync(IDisposableEmbeddingProvider embedder, IReadOnlyList<SeedMemory> memories)
{
    var texts = new string[memories.Count];
    for (var i = 0; i < memories.Count; i++)
    {
        texts[i] = $"[{memories[i].Project}/{memories[i].Category}] {memories[i].Fact}";
    }

    return await embedder.EmbedPassagesBulkAsync(texts);
}

static async Task<MetricStats> MeasureRepeatedMedianAsync(int repeat, int iterations, Func<int, int, Task> action)
{
    var runs = new MetricStats[repeat];
    for (var r = 0; r < repeat; r++)
    {
        var samples = new double[iterations];
        for (var i = 0; i < iterations; i++)
        {
            var sw = Stopwatch.StartNew();
            await action(r, i);
            sw.Stop();
            samples[i] = sw.Elapsed.TotalMilliseconds;
        }

        runs[r] = Summarize(samples);
    }

    var p50s = runs.Select(static s => s.P50).OrderBy(static x => x).ToArray();
    var p95s = runs.Select(static s => s.P95).OrderBy(static x => x).ToArray();
    var avgs = runs.Select(static s => s.Avg).OrderBy(static x => x).ToArray();
    var mid = repeat / 2;
    return new MetricStats(p50s[mid], p95s[mid], avgs[mid]);
}

static MetricStats Summarize(double[] samples)
{
    var sorted = (double[])samples.Clone();
    Array.Sort(sorted);
    var p50 = Percentile(sorted, 0.50);
    var p95 = Percentile(sorted, 0.95);
    var avg = sorted.Average();
    return new MetricStats(
        P50: Math.Round(p50, 3),
        P95: Math.Round(p95, 3),
        Avg: Math.Round(avg, 3));
}

static double Percentile(double[] sorted, double p)
{
    if (sorted.Length == 0)
    {
        return 0;
    }

    var idx = (int)Math.Ceiling(p * sorted.Length) - 1;
    idx = Math.Clamp(idx, 0, sorted.Length - 1);
    return sorted[idx];
}

static void PrintTable(BenchReport r)
{
    Console.WriteLine();
    Console.WriteLine("======================================================================");
    Console.WriteLine($" KnowledgeMcp Benchmark (docs={r.Docs}, memories={r.Memories}, iters={r.Iterations}, repeat={r.Repeat}, onnx={r.RealOnnx}, vec={r.VecEnabled})");
    Console.WriteLine("======================================================================");
    Console.WriteLine($" {"Metric",-32} {"p50",10} {"p95",10} {"avg/val",12}");
    Console.WriteLine("----------------------------------------------------------------------");
    Console.WriteLine($" {"cold_first_search_ms",-32} {"-",10} {"-",10} {r.ColdFirstSearchMs,10:F2} ms");
    PrintRow("query_embed (ms)", r.QueryEmbed);
    PrintRow("search_hybrid_warm (ms)", r.SearchHybridWarm);
    PrintRow("search_repeat_same_query (ms)", r.SearchRepeatSameQuery);
    PrintRow("search_lexical_only (ms)", r.SearchLexicalOnly);
    PrintRow("short_query_like (ms)", r.ShortQueryLike);
    PrintRow("get_item_30kb (ms)", r.GetItem30Kb);
    PrintRow("get_recent (ms)", r.GetRecent);
    PrintRow("recall (ms)", r.Recall);
    PrintRow("get_project_context (ms)", r.GetProjectContext);
    PrintRow("remember (ms)", r.Remember);
    PrintRow("search_cached_repeat (ms)", r.SearchCachedRepeat);
    PrintRow("get_recent_cached (ms)", r.GetRecentCached);
    PrintRow("recall_cached (ms)", r.RecallCached);
    PrintRow("context_cached (ms)", r.ContextCached);
    Console.WriteLine($" {"open_connection (µs)",-32} {r.OpenConnectionUs.P50,10:F1} {r.OpenConnectionUs.P95,10:F1} {r.OpenConnectionUs.Avg,9:F1} µs");
    Console.WriteLine($" {"embed_throughput (docs/s)",-32} {"-",10} {"-",10} {r.EmbedThroughputDocsPerSec,8:F2} /s");
    Console.WriteLine($" {"working_set_mb",-32} {"-",10} {"-",10} {r.WorkingSetMb,9:F1} MB");
    Console.WriteLine("======================================================================");
}

static void PrintRow(string label, MetricStats s)
    => Console.WriteLine($" {label,-32} {s.P50,10:F3} {s.P95,10:F3} {s.Avg,9:F3} ms");

static SyntheticCorpus GenerateCorpus(int docCount, int memoryCount)
{
    var rng = new Random(42);
    string[] kinds = ["trend", "hn", "release", "skill", "note"];
    string[] projects = ["alpha-api", "beta-web", "gamma-cli", "delta-worker", "global"];
    string[] categories = ["preference", "decision", "gotcha", "handoff", "todo", "checkpoint"];

    string[] enTopics =
    [
        "SQLite", "WAL", "FTS5", "sqlite-vec", "ONNX", "Runtime", "DotNet", "CSharp", "Kotlin",
        "Spring", "Redis", "MySQL", "MCP", "STDIO", "Hybrid", "Vector", "Search", "Latency",
        "Memory", "Cache", "Index", "Docker", "Kubernetes", "Cloudflare", "Workers", "Auth",
        "Token", "Streaming", "Concurrency", "Transaction", "Benchmark", "Quantization", "Pipeline"
    ];

    string[] koTopics =
    [
        "하이브리드", "검색", "로컬", "메모리", "트랜잭션", "캐시", "임베딩", "벡터", "최적화",
        "성능", "지연시간", "체크포인트", "아키텍처", "결정", "트러블슈팅", "마이그레이션",
        "동시성", "인덱스", "토큰", "절약", "배포", "테스트", "검증", "쿼리", "로그", "파이프라인"
    ];

    string[] headingTemplates =
    [
        "Overview", "Architecture", "성능 벤치마크", "Breaking Changes", "트러블슈팅",
        "Migration Notes", "SQLite 설정", "캐시 전략", "Security & Auth", "Next Steps"
    ];

    var baseTime = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
    var docs = new List<KnowledgeDocument>(docCount);
    var largeDocIds = new List<string>();

    for (var i = 0; i < docCount; i++)
    {
        var kind = kinds[i % kinds.Length];
        var t1 = enTopics[rng.Next(enTopics.Length)];
        var t2 = koTopics[rng.Next(koTopics.Length)];
        var t3 = enTopics[rng.Next(enTopics.Length)];
        var isLarge = i % 20 == 0; // 5% are ~30KB
        var targetBytes = isLarge ? 30_000 : rng.Next(1500, 6000);
        var headingCount = rng.Next(3, 11);

        var sb = new StringBuilder(targetBytes + 256);
        var title = $"{t1} {t2} {t3} Guide #{i}";
        sb.AppendLine($"# {title}");
        sb.AppendLine();

        var bytesPerSection = Math.Max(160, targetBytes / headingCount);
        for (var h = 0; h < headingCount; h++)
        {
            var hName = $"{headingTemplates[(i + h) % headingTemplates.Length]} {h + 1}";
            sb.AppendLine($"## {hName}");
            sb.AppendLine();
            var sectionStart = sb.Length;
            while (sb.Length - sectionStart < bytesPerSection)
            {
                var w1 = enTopics[rng.Next(enTopics.Length)];
                var w2 = koTopics[rng.Next(koTopics.Length)];
                var w3 = enTopics[rng.Next(enTopics.Length)];
                var w4 = koTopics[rng.Next(koTopics.Length)];
                sb.AppendLine($"- {w1} 기반 {w2} 파이프라인에서 {w3}와 {w4}를 조합하면 AI C# 검색 및 DB 캐시 응답성을 개선할 수 있습니다.");
            }

            sb.AppendLine();
        }

        var id = $"{kind}:bench-doc-{i:D5}";
        if (isLarge)
        {
            largeDocIds.Add(id);
        }

        var published = baseTime.AddHours(-(i % 600));
        var tags = $"{t1.ToLowerInvariant()},{t3.ToLowerInvariant()},{kind}";
        var summary = $"{t1} {t2} {t3} 요약 문서 #{i} — 로컬 하이브리드 검색과 캐시 최적화 패턴을 다룹니다.";

        docs.Add(new KnowledgeDocument(
            Id: id,
            Kind: kind,
            Title: title,
            SourceUrl: $"https://example.invalid/docs/{i}",
            PublishedAt: published,
            OneLineSummary: summary,
            Tags: tags,
            BodyMd: sb.ToString(),
            CollectedAt: baseTime));
    }

    var memories = new List<SeedMemory>(memoryCount);
    for (var i = 0; i < memoryCount; i++)
    {
        var proj = projects[i % projects.Length];
        var cat = categories[i % categories.Length];
        var w1 = enTopics[rng.Next(enTopics.Length)];
        var w2 = koTopics[rng.Next(koTopics.Length)];
        var w3 = enTopics[rng.Next(enTopics.Length)];
        var fact = $"[{proj}] {w1} {w2} 규칙 #{i}: {w3} 경로에서 트랜잭션 경합과 지연시간을 최소화하기 위해 WAL 및 인덱스 정책을 유지한다.";
        memories.Add(new SeedMemory(proj, cat, fact));
    }

    return new SyntheticCorpus(docs, memories, largeDocIds);
}

static string[] BuildDistinctQueries(int count)
{
    string[] seeds =
    [
        "SQLite WAL 하이브리드 검색",
        "ONNX 임베딩 지연시간 최적화",
        "FTS5 trigram 한국어 쿼리",
        "sqlite-vec 코사인 벡터 인덱스",
        "DotNet CSharp 메모리 캐시",
        "MCP STDIO 프로토콜 토큰 절약",
        "Kotlin Spring 트랜잭션 동시성",
        "Redis MySQL 마이그레이션 결정",
        "Cloudflare Workers 파이프라인 배포",
        "Docker Kubernetes 로그 트러블슈팅"
    ];

    var result = new string[count];
    for (var i = 0; i < count; i++)
    {
        var baseQ = seeds[i % seeds.Length];
        result[i] = i < seeds.Length ? baseQ : $"{baseQ} v{i / seeds.Length}";
    }

    return result;
}

static BenchOptions ParseArgs(string[] cliArgs)
{
    var docs = 2000;
    var memories = 500;
    var iterations = 200;
    var repeat = 1;
    string? outPath = null;
    var fake = false;

    for (var i = 0; i < cliArgs.Length; i++)
    {
        switch (cliArgs[i])
        {
            case "--docs" when i + 1 < cliArgs.Length:
                docs = int.Parse(cliArgs[++i], CultureInfo.InvariantCulture);
                break;
            case "--memories" when i + 1 < cliArgs.Length:
                memories = int.Parse(cliArgs[++i], CultureInfo.InvariantCulture);
                break;
            case "--iterations" when i + 1 < cliArgs.Length:
                iterations = int.Parse(cliArgs[++i], CultureInfo.InvariantCulture);
                break;
            case "--repeat" when i + 1 < cliArgs.Length:
                repeat = Math.Max(1, int.Parse(cliArgs[++i], CultureInfo.InvariantCulture));
                break;
            case "--out" when i + 1 < cliArgs.Length:
                outPath = cliArgs[++i];
                break;
            case "--fake-embeddings":
                fake = true;
                break;
        }
    }

    return new BenchOptions(docs, memories, iterations, repeat, outPath, fake);
}

internal interface IDisposableEmbeddingProvider : IEmbeddingProvider, IDisposable
{
    Task<float[][]> EmbedPassagesBulkAsync(IReadOnlyList<string> texts, CancellationToken ct = default);
}

internal sealed class RealEmbeddingAdapter(LocalOnnxEmbeddingProvider inner) : IDisposableEmbeddingProvider
{
    public int Dimensions => inner.Dimensions;
    public Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default) => inner.EmbedQueryAsync(text, ct);
    public Task<float[]> EmbedPassageAsync(string text, CancellationToken ct = default) => inner.EmbedPassageAsync(text, ct);

    public async Task<float[][]> EmbedPassagesBulkAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        var list = await inner.EmbedPassagesAsync(texts, ct: ct);
        return list is float[][] arr ? arr : [.. list];
    }

    public void Dispose() => inner.Dispose();
}

internal sealed class FakeEmbeddingProvider(int seed) : IDisposableEmbeddingProvider
{
    public int Dimensions => KnowledgeDb.EmbeddingDimensions;

    public Task<float[]> EmbedQueryAsync(string text, CancellationToken ct = default)
        => Task.FromResult(MakeUnitVector(text, seed));

    public Task<float[]> EmbedPassageAsync(string text, CancellationToken ct = default)
        => Task.FromResult(MakeUnitVector(text, seed));

    public Task<float[][]> EmbedPassagesBulkAsync(IReadOnlyList<string> texts, CancellationToken ct = default)
    {
        var results = new float[texts.Count][];
        for (var i = 0; i < texts.Count; i++)
        {
            results[i] = MakeUnitVector(texts[i], seed);
        }

        return Task.FromResult(results);
    }

    private static float[] MakeUnitVector(string text, int seed)
    {
        var h = HashCode.Combine(seed, text);
        var rng = new Random(h);
        var v = new float[KnowledgeDb.EmbeddingDimensions];
        var sumSq = 0f;
        for (var i = 0; i < v.Length; i++)
        {
            v[i] = (float)(rng.NextDouble() * 2.0 - 1.0);
            sumSq += v[i] * v[i];
        }

        var norm = MathF.Sqrt(sumSq);
        for (var i = 0; i < v.Length; i++)
        {
            v[i] /= norm;
        }

        return v;
    }

    public void Dispose()
    {
    }
}

internal sealed record BenchOptions(int Docs, int Memories, int Iterations, int Repeat, string? OutPath, bool FakeEmbeddings);
internal sealed record SeedMemory(string Project, string Category, string Fact);
internal sealed record SyntheticCorpus(List<KnowledgeDocument> Docs, List<SeedMemory> Memories, List<string> LargeDocIds);
internal sealed record MetricStats(double P50, double P95, double Avg);

internal sealed record BenchReport(
    string TimestampUtc,
    int Docs,
    int Memories,
    int Iterations,
    int Repeat,
    bool RealOnnx,
    bool VecEnabled,
    double ColdFirstSearchMs,
    MetricStats QueryEmbed,
    MetricStats SearchHybridWarm,
    MetricStats SearchRepeatSameQuery,
    MetricStats SearchLexicalOnly,
    MetricStats ShortQueryLike,
    MetricStats GetItem30Kb,
    MetricStats GetRecent,
    MetricStats Recall,
    MetricStats GetProjectContext,
    MetricStats Remember,
    MetricStats SearchCachedRepeat,
    MetricStats GetRecentCached,
    MetricStats RecallCached,
    MetricStats ContextCached,
    MetricStats OpenConnectionUs,
    double EmbedThroughputDocsPerSec,
    double Embed200ElapsedMs,
    double WorkingSetMb);
