using System.ComponentModel;
using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Memory;
using ModelContextProtocol.Server;

namespace KnowledgeMcp.Mcp;

[McpServerToolType]
public sealed class MemoryTools(MemoryRepository repository, IEmbeddingProvider? embeddingProvider = null)
{
    [McpServerTool(Name = "remember")]
    [Description("멀티 에이전트(Antigravity, Codex, Claude, Gemini)가 공유하는 로컬 메모리(agent_memories)에 핵심 사실 1건(최대 500자)을 저장합니다. 유사 벡터가 있으면 자동 중복 병합하거나 충돌 힌트를 반환합니다. 긴 마크다운 문서는 add_note를 사용하세요.")]
    public async Task<RememberResult> Remember(
        [Description("저장할 핵심 사실·선호·함정·인계 내용 (1~3문장, 최대 500자)")] string fact,
        [Description("카테고리: preference | decision | gotcha | handoff | todo")] string category,
        [Description("프로젝트명 (생략 시 'global' 전역 사용자 선호/규칙으로 저장)")] string? project = null,
        [Description("선택: 교체(폐기)할 기존 기억 ID (예: mem:abc123def456)")] string? supersede_id = null,
        [Description("선택: 만료 기간(일). 생략 시 handoff/todo는 14일, 나머지는 영구 보관. 0 지정 시 영구 보관")] int? ttl_days = null,
        CancellationToken ct = default)
    {
        ReadOnlyMemory<float>? embedding = null;
        if (embeddingProvider is not null && repository.VectorEnabled && !string.IsNullOrWhiteSpace(fact))
        {
            embedding = await EmbedMemoryPassageAsync(embeddingProvider, fact, category, project, ct);
        }

        return await repository.RememberAsync(
            fact: fact,
            category: category,
            project: project,
            embedding: embedding,
            supersedeId: supersede_id,
            ttlDays: ttl_days,
            ct: ct);
    }

    [McpServerTool(Name = "recall", ReadOnly = true)]
    [Description("로컬 공유 메모리(agent_memories)에서 FTS5 + sqlite-vec 하이브리드(RRF)로 관련 기억을 검색합니다. project 지정 시 해당 프로젝트와 global 기억을 함께 반환합니다.")]
    public async Task<IReadOnlyList<MemoryItem>> Recall(
        [Description("검색 키워드 또는 의미 질의 (한국어/영문 모두 지원)")] string query,
        [Description("선택: 프로젝트명 (지정 시 해당 프로젝트 + global 함께 조회, 생략 또는 '*' 시 전체 조회)")] string? project = null,
        [Description("선택 필터: preference | decision | gotcha | handoff | todo")] string? category = null,
        [Description("최대 반환 개수 (기본 5, 최대 10)")] int limit = 5,
        CancellationToken ct = default)
    {
        ReadOnlyMemory<float>? queryVec = null;
        if (embeddingProvider is not null && repository.VectorEnabled && !string.IsNullOrWhiteSpace(query))
        {
            queryVec = await embeddingProvider.EmbedQueryAsync(query, ct);
        }

        return await repository.RecallAsync(query, queryVec, project, category, Math.Clamp(limit, 1, 10), ct);
    }

    [McpServerTool(Name = "get_project_context", ReadOnly = true)]
    [Description("새 세션 시작 시 1회 호출용 원샷 브리핑: 전역 사용자 선호(global) + 해당 프로젝트의 활성 작업 인계(handoff/todo) + 핵심 결정·함정(decision/gotcha)을 최소 토큰으로 반환합니다.")]
    public Task<ProjectContextResult> GetProjectContext(
        [Description("프로젝트명 (예: outdoor-gonogo-pwa, theme-video-factory)")] string project,
        [Description("섹션별 최대 항목 수 (기본 5, 최대 10)")] int limit_per_section = 5,
        CancellationToken ct = default)
        => repository.GetProjectContextAsync(project, Math.Clamp(limit_per_section, 1, 10), ct);

    [McpServerTool(Name = "forget", Destructive = true, Idempotent = true)]
    [Description("완료된 todo나 폐기된 기억을 ID(mem:...) 기준으로 로컬 공유 메모리와 벡터 색인에서 즉시 삭제합니다.")]
    public Task<ForgetResult> Forget(
        [Description("삭제할 기억 ID (예: mem:abc123def456)")] string id,
        CancellationToken ct = default)
        => repository.ForgetAsync(id, ct);

    private static async Task<ReadOnlyMemory<float>> EmbedMemoryPassageAsync(
        IEmbeddingProvider provider,
        string fact,
        string category,
        string? project,
        CancellationToken ct)
    {
        var normalizedProject = MemoryRepository.NormalizeProject(project);
        var normalizedCategory = MemoryRepository.NormalizeAndValidateCategory(category);
        return await provider.EmbedPassageAsync($"[{normalizedProject}/{normalizedCategory}] {fact}", ct);
    }
}
