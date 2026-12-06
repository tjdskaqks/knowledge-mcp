using System.Text.Json.Serialization;
using KnowledgeMcp.Collectors;
using KnowledgeMcp.Mcp;
using KnowledgeMcp.Storage;

namespace KnowledgeMcp.Serialization;

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(HnAlgoliaCollector.AlgoliaResponse))]
[JsonSerializable(typeof(GitHubSearchCollector.GitHubSearchResponse))]
[JsonSerializable(typeof(List<GitHubReleaseCollector.GitHubReleaseItem>))]
[JsonSerializable(typeof(IReadOnlyList<KnowledgeSummary>))]
[JsonSerializable(typeof(List<KnowledgeSummary>))]
[JsonSerializable(typeof(KnowledgeSummary))]
[JsonSerializable(typeof(KnowledgeItemResult))]
[JsonSerializable(typeof(AddedNoteResult))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(List<string>))]
internal partial class KnowledgeJsonContext : JsonSerializerContext;
