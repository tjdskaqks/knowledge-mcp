using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Serialization;

namespace KnowledgeMcp.Cli;

public sealed record CliRememberItem(
    string Fact,
    string Category,
    string? Project = null,
    string? Slot = null,
    [property: JsonPropertyName("ttl_days")] int? TtlDays = null,
    [property: JsonPropertyName("related_files")] string? RelatedFiles = null,
    [property: JsonPropertyName("supersede_id")] string? SupersedeId = null);

public sealed record CliRememberBatchResult(
    int Created,
    int Merged,
    int Superseded,
    int Rejected,
    IReadOnlyList<string> SavedIds,
    IReadOnlyList<string> Errors);

public static class RememberCliService
{
    public const int MaxBatchItems = 5;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        TypeInfoResolver = KnowledgeJsonContext.Default
    };

    public static List<CliRememberItem> ParseBatchJson(string rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            return [];
        }

        var items = JsonSerializer.Deserialize(rawJson, KnowledgeJsonContext.Default.ListCliRememberItem);
        if (items is null || items.Count == 0)
        {
            return [];
        }

        return items.Count > MaxBatchItems ? items.GetRange(0, MaxBatchItems) : items;
    }

    public static string SerializeResult(CliRememberBatchResult result)
        => JsonSerializer.Serialize(result, JsonOptions);

    public static async Task<CliRememberBatchResult> ExecuteBatchAsync(
        MemoryRepository repository,
        IReadOnlyList<CliRememberItem> items,
        string? defaultProject = null,
        IEmbeddingProvider? embeddingProvider = null,
        CancellationToken ct = default)
    {
        var created = 0;
        var merged = 0;
        var superseded = 0;
        var rejected = 0;
        var savedIds = new List<string>(Math.Min(items.Count, MaxBatchItems));
        var errors = new List<string>();

        var count = Math.Min(items.Count, MaxBatchItems);
        for (var i = 0; i < count; i++)
        {
            var item = items[i];
            try
            {
                var normalizedFact = MemoryRepository.NormalizeAndValidateFact(item.Fact);
                var normalizedCategory = MemoryRepository.NormalizeAndValidateCategory(item.Category);
                var normalizedProject = MemoryRepository.NormalizeProject(
                    string.IsNullOrWhiteSpace(item.Project) ? defaultProject : item.Project);

                ReadOnlyMemory<float>? embedding = null;
                if (embeddingProvider is not null && repository.VectorEnabled)
                {
                    embedding = await embeddingProvider.EmbedPassageAsync(
                        LocalOnnxEmbeddingProvider.BuildMemoryEmbeddingText(normalizedProject, normalizedCategory, normalizedFact),
                        ct);
                }

                var saved = await repository.RememberAsync(
                    fact: normalizedFact,
                    category: normalizedCategory,
                    project: normalizedProject,
                    embedding: embedding,
                    supersedeId: item.SupersedeId,
                    ttlDays: item.TtlDays,
                    slot: item.Slot,
                    relatedFiles: item.RelatedFiles,
                    ct: ct,
                    alreadyValidated: true);

                savedIds.Add(saved.Memory.Id);
                if (string.Equals(saved.Status, "merged_duplicate", StringComparison.Ordinal))
                {
                    merged++;
                }
                else if (string.Equals(saved.Status, "updated_slot", StringComparison.Ordinal) || saved.SupersededId is not null)
                {
                    superseded++;
                }
                else
                {
                    created++;
                }
            }
            catch (ArgumentException ex)
            {
                rejected++;
                errors.Add(ex.Message);
            }
        }

        return new CliRememberBatchResult(created, merged, superseded, rejected, savedIds, errors);
    }
}
