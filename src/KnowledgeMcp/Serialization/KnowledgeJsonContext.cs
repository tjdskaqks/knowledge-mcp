using System.Text.Json.Serialization;
using KnowledgeMcp.Cli;
using KnowledgeMcp.Collectors;
using KnowledgeMcp.Diagnostics;
using KnowledgeMcp.Eval;
using KnowledgeMcp.Maintenance;
using KnowledgeMcp.Mcp;
using KnowledgeMcp.Memory;
using KnowledgeMcp.Storage;
using KnowledgeMcp.Sync;

namespace KnowledgeMcp.Serialization;

[JsonSourceGenerationOptions(
    PropertyNameCaseInsensitive = true,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(HnAlgoliaCollector.AlgoliaResponse))]
[JsonSerializable(typeof(GitHubSearchCollector.GitHubSearchResponse))]
[JsonSerializable(typeof(List<GitHubReleaseCollector.GitHubReleaseItem>))]
[JsonSerializable(typeof(IReadOnlyList<KnowledgeSummary>))]
[JsonSerializable(typeof(List<KnowledgeSummary>))]
[JsonSerializable(typeof(KnowledgeSummary))]
[JsonSerializable(typeof(KnowledgeItemResult))]
[JsonSerializable(typeof(IReadOnlyList<KnowledgeItemResult>))]
[JsonSerializable(typeof(List<KnowledgeItemResult>))]
[JsonSerializable(typeof(KnowledgeStatsResult))]
[JsonSerializable(typeof(AddedNoteResult))]
[JsonSerializable(typeof(MemoryItem))]
[JsonSerializable(typeof(IReadOnlyList<MemoryItem>))]
[JsonSerializable(typeof(List<MemoryItem>))]
[JsonSerializable(typeof(RememberResult))]
[JsonSerializable(typeof(ProjectContextResult))]
[JsonSerializable(typeof(ForgetResult))]
[JsonSerializable(typeof(DoctorReport))]
[JsonSerializable(typeof(DoctorFixResult))]
[JsonSerializable(typeof(LocalLlmProbeReport))]
[JsonSerializable(typeof(LocalOcrProbeReport))]
[JsonSerializable(typeof(EvalReport))]
[JsonSerializable(typeof(EvalQueryResult))]
[JsonSerializable(typeof(IReadOnlyList<EvalQueryResult>))]
[JsonSerializable(typeof(SyncOpRecord))]
[JsonSerializable(typeof(SyncReport))]
[JsonSerializable(typeof(SyncDriftReport))]
[JsonSerializable(typeof(ConsolidationReport))]
[JsonSerializable(typeof(DuplicateMemoryGroup))]
[JsonSerializable(typeof(IReadOnlyList<DuplicateMemoryGroup>))]
[JsonSerializable(typeof(CliRememberItem))]
[JsonSerializable(typeof(List<CliRememberItem>))]
[JsonSerializable(typeof(CliRememberBatchResult))]
[JsonSerializable(typeof(HardwareProfile))]
[JsonSerializable(typeof(OnnxTuningRecommendation))]
[JsonSerializable(typeof(EmbeddingFitEntry))]
[JsonSerializable(typeof(IReadOnlyList<EmbeddingFitEntry>))]
[JsonSerializable(typeof(SkillHygieneReport))]
[JsonSerializable(typeof(SkillHygieneIssue))]
[JsonSerializable(typeof(IReadOnlyList<SkillHygieneIssue>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(List<string>))]
internal partial class KnowledgeJsonContext : JsonSerializerContext;
