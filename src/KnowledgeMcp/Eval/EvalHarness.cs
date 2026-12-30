using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Serialization;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Eval;

public sealed record EvalQueryResult(
    string Query,
    string ExpectedId,
    int Rank,
    bool HitAtK,
    double ReciprocalRank);

public sealed record EvalReport(
    string Version,
    int TopK,
    int TotalQueries,
    double RecallAtK,
    double Mrr,
    bool DuplicateGuardPassed,
    bool ContradictionFixturePassed,
    int BannerBytes,
    int BannerEstTokens,
    bool BannerWithinBudget,
    bool Passed,
    IReadOnlyList<EvalQueryResult> QueryResults);

/// <summary>
/// Deterministic offline evaluation harness measuring Recall@k, MRR, duplicate/contradiction guardrails,
/// and session banner token/byte budget before any threshold or model change.
/// </summary>
public static class EvalHarness
{
    public const int DefaultTopK = 5;
    public const int BannerMaxBytes = 2048;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = KnowledgeJsonContext.Default
    };

    public static async Task<EvalReport> RunAsync(
        IEmbeddingProvider? embeddingProvider = null,
        int topK = DefaultTopK,
        CancellationToken ct = default)
    {
        topK = Math.Clamp(topK, 1, 10);

        using var db = KnowledgeDb.Initialize(":memory:");
        var docsRepo = new KnowledgeRepository(db);
        var memRepo = new MemoryRepository(db);
        var now = DateTimeOffset.UtcNow;

        // 1. Seed realistic bilingual (EN + KO) golden documents
        KnowledgeDocument[] goldenDocs =
        [
            new("note:sqlite-wal", "note", "SQLite WAL & Dual-FTS5 Architecture", null, now,
                "SQLite WAL mode with unicode61 and trigram FTS5 for 2-char Korean search.", "sqlite,fts5,adr",
                "# SQLite WAL & Dual-FTS5\n\n## Concurrency\nEnable PRAGMA journal_mode = WAL and busy_timeout = 5000.\n\n## Korean Search\nDual-FTS5 combines unicode61 prefix=2 with trigram for 한국어 2글자 검색.", now),
            new("note:onnx-tuning", "note", "Local ONNX CPU Thread Tuning", null, now,
                "Auto-tune intra_op threads on AVX-VNNI laptops for 3.4ms warm embeddings.", "onnx,perf",
                "# Local ONNX Tuning\n\n## Threads\nUse HardwareProbe to cap intra_op threads to cores/2 (max 6) and inter_op=1.", now),
            new("note:zero-telemetry", "note", "CI-Enforced Zero Telemetry Security", null, now,
                "Static source audit guarantees zero outbound network calls during serve.", "security,ci",
                "# Zero Telemetry\n\n## Static Audit\nSecurityEnforcementTests blocks outbound HTTP and socket calls in serve and goal_guard.py.", now),
            new("note:oplog-sync", "note", "Append-Only Op-Log Sync with HLC", null, now,
                "Device-scoped JSONL op-logs with HLC and tombstones for conflict-free PC-VM sync.", "sync,hlc,adr",
                "# Op-Log Sync\n\n## Conflict Resolution\nEach device appends only to oplog-<device>.jsonl; HLC + slot_version prevents stale overwrites.", now)
        ];
        await docsRepo.UpsertBatchAsync(goldenDocs, ct);

        if (embeddingProvider is not null && db.VectorEnabled)
        {
            var batch = new List<(string Id, ReadOnlyMemory<float> Embedding)>(goldenDocs.Length);
            foreach (var doc in goldenDocs)
            {
                var vec = await embeddingProvider.EmbedPassageAsync(LocalOnnxEmbeddingProvider.BuildDocumentEmbeddingText(doc), ct);
                batch.Add((doc.Id, vec));
            }

            await docsRepo.UpsertVectorBatchAsync(batch, ct);
        }

        // 2. Seed realistic memories
        var m1 = await memRepo.RememberAsync("Use PRAGMA busy_timeout=5000 and WAL mode for concurrent MCP clients.", "decision", "knowledge-mcp", ct: ct);
        var m2 = await memRepo.RememberAsync("Windows stdin defaults to cp949; always use UTF-8 StreamReader for Korean JSON.", "gotcha", "knowledge-mcp", ct: ct);
        var m3 = await memRepo.RememberAsync("Always respond in natural Korean with concise summaries.", "preference", "global", ct: ct);
        var m4 = await memRepo.RememberAsync("v2.8 P0 slice 1 eval harness in progress; next: Schema v3 ULID + HLC.", "checkpoint", "knowledge-mcp", slot: "active-goal", ct: ct);

        // 3. Evaluate golden queries (Docs + Memories)
        (string Query, string ExpectedId, bool IsMemory)[] goldenQueries =
        [
            ("한국어 2글자 검색", "note:sqlite-wal", false),
            ("AVX-VNNI intra_op threads", "note:onnx-tuning", false),
            ("zero outbound network calls", "note:zero-telemetry", false),
            ("oplog HLC slot_version", "note:oplog-sync", false),
            ("Windows cp949 Korean JSON", m2.Memory.Id, true),
            ("busy_timeout WAL concurrent", m1.Memory.Id, true),
            ("natural Korean concise", m3.Memory.Id, true),
            ("eval harness Schema v3", m4.Memory.Id, true)
        ];

        var queryResults = new List<EvalQueryResult>(goldenQueries.Length);
        var hits = 0;
        var rrSum = 0.0;

        foreach (var (query, expectedId, isMemory) in goldenQueries)
        {
            IReadOnlyList<string> rankedIds;
            if (isMemory)
            {
                var memHits = await memRepo.RecallAsync(query, queryEmbedding: null, project: "*", limit: topK, ct: ct);
                rankedIds = memHits.Select(static x => x.Id).ToArray();
            }
            else
            {
                var docHits = await docsRepo.SearchAsync(query, kind: null, limit: topK, ct: ct);
                rankedIds = docHits.Select(static x => x.Id).ToArray();
            }

            var rank = -1;
            for (var i = 0; i < rankedIds.Count; i++)
            {
                if (string.Equals(rankedIds[i], expectedId, StringComparison.Ordinal))
                {
                    rank = i + 1;
                    break;
                }
            }

            var hit = rank > 0 && rank <= topK;
            var rr = hit ? 1.0 / rank : 0.0;
            if (hit)
            {
                hits++;
                rrSum += rr;
            }

            queryResults.Add(new EvalQueryResult(query, expectedId, rank, hit, Math.Round(rr, 4)));
        }

        // 4. Duplicate guard fixture: exact duplicate merges cleanly without creating a second row
        var dupAttempt = await memRepo.RememberAsync(
            "Use PRAGMA busy_timeout=5000 and WAL mode for concurrent MCP clients.",
            "decision",
            "knowledge-mcp",
            ct: ct);
        var duplicateGuardPassed = string.Equals(dupAttempt.Status, "merged_duplicate", StringComparison.Ordinal)
            && string.Equals(dupAttempt.Memory.Id, m1.Memory.Id, StringComparison.Ordinal);

        // 5. Contradiction fixture: superseding a decision archives the old one and returns only the new one in active recall
        var contraNew = await memRepo.RememberAsync(
            "Use PRAGMA busy_timeout=10000 and WAL mode for high-concurrency MCP clients.",
            "decision",
            "knowledge-mcp",
            supersedeId: m1.Memory.Id,
            ct: ct);
        var activeDecisions = await memRepo.RecallAsync("busy_timeout", queryEmbedding: null, project: "knowledge-mcp", category: "decision", limit: 5, ct: ct);
        var contradictionPassed = activeDecisions.Any(d => d.Id == contraNew.Memory.Id)
            && activeDecisions.All(d => d.Id != m1.Memory.Id);

        // 6. Banner byte & token budget fixture (2,048 B cap)
        var ctx = await memRepo.GetProjectContextAsync("knowledge-mcp", limitPerSection: 5, ct: ct);
        var bannerText = BuildSimulatedBanner(ctx);
        var bannerBytes = Encoding.UTF8.GetByteCount(bannerText);
        var bannerTokens = TextFormatting.EstimateTokens(bannerText);
        var bannerOk = bannerBytes is > 0 and <= BannerMaxBytes;

        var recallAtK = goldenQueries.Length > 0 ? Math.Round((double)hits / goldenQueries.Length, 4) : 0.0;
        var mrr = goldenQueries.Length > 0 ? Math.Round(rrSum / goldenQueries.Length, 4) : 0.0;
        var passed = recallAtK >= 0.85 && mrr >= 0.75 && duplicateGuardPassed && contradictionPassed && bannerOk;

        return new EvalReport(
            Version: AppInfo.Version,
            TopK: topK,
            TotalQueries: goldenQueries.Length,
            RecallAtK: recallAtK,
            Mrr: mrr,
            DuplicateGuardPassed: duplicateGuardPassed,
            ContradictionFixturePassed: contradictionPassed,
            BannerBytes: bannerBytes,
            BannerEstTokens: bannerTokens,
            BannerWithinBudget: bannerOk,
            Passed: passed,
            QueryResults: queryResults);
    }

    public static string SerializeJson(EvalReport report)
        => JsonSerializer.Serialize(report, JsonOptions);

    private static string BuildSimulatedBanner(ProjectContextResult ctx)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"<knowledge_session_context project=\"{ctx.Project}\" trigger=\"eval\">");
        foreach (var cp in ctx.ActiveCheckpoints.Take(2))
        {
            sb.AppendLine($"- [checkpoint] {cp.Fact}");
        }

        foreach (var d in ctx.ProjectDecisionsAndGotchas.Take(4))
        {
            sb.AppendLine($"- [{d.Category}] {d.Fact}");
        }

        foreach (var p in ctx.GlobalPreferences.Take(2))
        {
            sb.AppendLine($"- [preference] {p.Fact}");
        }

        sb.AppendLine("</knowledge_session_context>");
        return sb.ToString();
    }
}
