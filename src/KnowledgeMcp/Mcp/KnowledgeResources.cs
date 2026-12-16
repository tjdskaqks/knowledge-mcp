using System.ComponentModel;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Serialization;
using KnowledgeMcp.Storage;
using ModelContextProtocol;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace KnowledgeMcp.Mcp;

public sealed record KnowledgeStatsResult(
    string Version,
    int SchemaVersion,
    int DocCount,
    int MemoryCount,
    long WalBytes,
    string VectorIndexMode,
    int InMemoryDocVectors,
    int InMemoryMemoryVectors,
    long CacheHits,
    long CacheMisses,
    double CacheHitRate,
    long EstimatedCharsSaved,
    long EstimatedTokensSaved,
    int PersistentQueryCacheEntries);

[McpServerResourceType]
public sealed class KnowledgeResources(
    KnowledgeRepository docsRepository,
    MemoryRepository memoryRepository,
    KnowledgeDb? db = null,
    ReadCache? cache = null,
    IEmbeddingProvider? embeddingProvider = null)
{
    private static readonly JsonSerializerOptions ResourceJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = KnowledgeJsonContext.Default
    };

    [McpServerResource(UriTemplate = "knowledge://stats", Name = "knowledge_stats", MimeType = "application/json")]
    [Description("Read local cache hit rate, estimated token savings from excerpts/compact views, SIMD vector index mode, and SQLite WAL stats (zero extra tools).")]
    public async Task<ResourceContents> GetStatsResource(CancellationToken ct = default)
    {
        var docCount = await docsRepository.CountAsync(ct);
        var memoryCount = await memoryRepository.MemoryCountAsync(ct);
        var cacheStats = cache?.GetStats() ?? new ReadCacheStats(0, 0, 0.0, 0, 0, 0);
        var qcacheEntries = embeddingProvider is LocalOnnxEmbeddingProvider localOnnx
            ? localOnnx.PersistentQueryCacheCount()
            : 0;

        var stats = new KnowledgeStatsResult(
            Version: AppInfo.Version,
            SchemaVersion: db?.GetSchemaVersion() ?? KnowledgeDb.CurrentSchemaVersion,
            DocCount: docCount,
            MemoryCount: memoryCount,
            WalBytes: db?.GetWalFileBytes() ?? 0,
            VectorIndexMode: db?.VectorIndex.Mode ?? (docsRepository.VectorEnabled ? "sqlite-vec" : "fts5-only"),
            InMemoryDocVectors: db?.VectorIndex.LoadedDocVectorCount ?? 0,
            InMemoryMemoryVectors: db?.VectorIndex.LoadedMemoryVectorCount ?? 0,
            CacheHits: cacheStats.Hits,
            CacheMisses: cacheStats.Misses,
            CacheHitRate: cacheStats.HitRate,
            EstimatedCharsSaved: cacheStats.EstimatedCharsSaved,
            EstimatedTokensSaved: cacheStats.EstimatedTokensSaved,
            PersistentQueryCacheEntries: qcacheEntries);

        var json = JsonSerializer.Serialize(stats, ResourceJsonOptions);
        return new TextResourceContents
        {
            Uri = "knowledge://stats",
            MimeType = "application/json",
            Text = json
        };
    }

    [McpServerResource(UriTemplate = "knowledge://item/{id}", Name = "knowledge_item", MimeType = "text/markdown")]
    [Description("Read a knowledge document or ADR note markdown body by ID (capped at 32,000 chars).")]
    public async Task<ResourceContents> GetItemResource(
        [Description("Document ID (e.g. note:my-adr or URL-encoded ID)")] string id,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(id))
        {
            throw new McpException("Document ID must not be empty.");
        }

        var decodedId = Uri.UnescapeDataString(id);
        var doc = await docsRepository.GetByIdAsync(decodedId, ct);
        if (doc is null)
        {
            throw new McpException($"Document not found: {decodedId}");
        }

        var body = TextFormatting.TruncateWithBanner(doc.BodyMd, KnowledgeTools.MaxItemBodyLength) ?? string.Empty;

        return new TextResourceContents
        {
            Uri = $"knowledge://item/{id}",
            MimeType = "text/markdown",
            Text = body
        };
    }

    [McpServerResource(UriTemplate = "knowledge://context/{project}", Name = "project_context", MimeType = "application/json")]
    [Description("Read the one-shot session context JSON (checkpoints, global preferences, handoffs, decisions, gotchas) for a project.")]
    public async Task<ResourceContents> GetProjectContextResource(
        [Description("Project slug (e.g. knowledge-mcp or global)")] string project,
        CancellationToken ct = default)
    {
        var decodedProject = string.IsNullOrWhiteSpace(project) ? "global" : Uri.UnescapeDataString(project);
        var context = await memoryRepository.GetProjectContextAsync(decodedProject, limitPerSection: 5, ct);
        var budgeted = MemoryTools.ApplyContextCharBudget(context, MemoryTools.DefaultContextMaxChars);
        var json = JsonSerializer.Serialize(budgeted, ResourceJsonOptions);

        return new TextResourceContents
        {
            Uri = $"knowledge://context/{project}",
            MimeType = "application/json",
            Text = json
        };
    }
}
