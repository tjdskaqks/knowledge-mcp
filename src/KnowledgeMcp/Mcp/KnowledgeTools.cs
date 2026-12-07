using System.ComponentModel;
using KnowledgeMcp.Embeddings;
using KnowledgeMcp.Storage;
using ModelContextProtocol.Server;

namespace KnowledgeMcp.Mcp;

public sealed record KnowledgeItemResult(
    bool Found,
    string Id,
    string? Kind = null,
    string? Title = null,
    string? SourceUrl = null,
    string? PublishedAt = null,
    string? Tags = null,
    string? BodyMd = null,
    IReadOnlyList<string>? Headings = null,
    string? Message = null);

public sealed record AddedNoteResult(
    string Id,
    string Title,
    string PublishedAt,
    string OneLineSummary,
    string Tags);

[McpServerToolType]
public sealed class KnowledgeTools(KnowledgeRepository repository, IEmbeddingProvider? embeddingProvider = null)
{
    public const int MaxItemBodyLength = 32_000;

    [McpServerTool(Name = "search_tech_radar", ReadOnly = true, OpenWorld = false)]
    [Description("로컬 IT/AI 지식 DB에서 FTS5 키워드 + sqlite-vec 시맨틱 하이브리드(RRF)로 검색해 ID와 240자 이내 한 줄 요약 목록만 반환합니다(본문 제외). 상세 본문은 필요한 항목만 get_item으로 조회하세요.")]
    public async Task<IReadOnlyList<KnowledgeSummary>> SearchTechRadar(
        [Description("검색 키워드 또는 의미 질의 (한국어/영문 모두 지원)")] string query,
        [Description("선택 필터: trend | hn | release | skill | note")] string? kind = null,
        [Description("최대 반환 개수 (기본 5, 최대 10)")] int limit = 5,
        CancellationToken ct = default)
    {
        var validatedKind = KnowledgeRepository.NormalizeAndValidateKind(kind);
        var clamped = Math.Clamp(limit, 1, 10);

        if (embeddingProvider is not null && repository.VectorEnabled && !string.IsNullOrWhiteSpace(query))
        {
            var queryVec = await embeddingProvider.EmbedQueryAsync(query, ct);
            return await repository.SearchHybridAsync(query, queryVec, validatedKind, clamped, ct);
        }

        return await repository.SearchAsync(query, validatedKind, clamped, ct);
    }

    [McpServerTool(Name = "get_item", ReadOnly = true, OpenWorld = false)]
    [Description("search_tech_radar, get_recent, get_architecture_note로 찾은 특정 문서 ID의 마크다운 본문, 헤딩 목차(headings), 태그, 출처 URL을 반환합니다. 긴 문서에서 특정 ## 섹션만 필요하면 section 파라미터를 지정하세요.")]
    public async Task<KnowledgeItemResult> GetItem(
        [Description("문서 ID (예: hn:123456, gh:owner/repo, rel:owner/repo@v1.0, note:slug)")] string id,
        [Description("선택: 발췌할 마크다운 헤딩(##/###) 섹션명 (예: 'Breaking Changes'). 미지정 시 전체 본문 반환")] string? section = null,
        CancellationToken ct = default)
    {
        var doc = await repository.GetByIdAsync(id, ct);
        if (doc is null)
        {
            return new KnowledgeItemResult(Found: false, Id: id, Message: $"Not found: {id}");
        }

        var headings = TextFormatting.ExtractHeadings(doc.BodyMd);
        string? rawBody;
        string? message = null;

        if (!string.IsNullOrWhiteSpace(section))
        {
            rawBody = TextFormatting.ExtractSection(doc.BodyMd, section);
            if (rawBody is null)
            {
                var available = headings.Count > 0 ? string.Join(", ", headings) : "(none)";
                message = $"Section '{section}' not found. Available headings: {available}";
            }
        }
        else
        {
            rawBody = doc.BodyMd;
        }

        var bodyMd = rawBody is null || rawBody.Length <= MaxItemBodyLength
            ? rawBody
            : string.Concat(rawBody.AsSpan(0, MaxItemBodyLength), "\n\n...[truncated: exceeded 32,000 chars]");

        return new KnowledgeItemResult(
            Found: true,
            Id: doc.Id,
            Kind: doc.Kind,
            Title: doc.Title,
            SourceUrl: doc.SourceUrl,
            PublishedAt: KnowledgeRepository.FormatUtc(doc.PublishedAt),
            Tags: doc.Tags,
            BodyMd: bodyMd,
            Headings: headings,
            Message: message);
    }

    [McpServerTool(Name = "get_recent", ReadOnly = true, OpenWorld = false)]
    [Description("최근 수집된 IT/AI 트렌드, 릴리스, 스킬, 노트 항목의 요약 목록을 최신순으로 반환합니다(본문 제외).")]
    public Task<IReadOnlyList<KnowledgeSummary>> GetRecent(
        [Description("선택 필터: trend | hn | release | skill | note")] string? kind = null,
        [Description("조회 기간(일, 기본 7)")] int since_days = 7,
        [Description("최대 반환 개수 (기본 10, 최대 10)")] int limit = 10,
        CancellationToken ct = default)
    {
        var validatedKind = KnowledgeRepository.NormalizeAndValidateKind(kind);
        return repository.GetRecentAsync(validatedKind, Math.Max(1, since_days), Math.Clamp(limit, 1, 10), ct);
    }

    [McpServerTool(Name = "get_architecture_note", ReadOnly = true, OpenWorld = false)]
    [Description("개인 아키텍처 결정(ADR) 및 트러블슈팅 노트(kind='note') 범위에서 주제별 요약 목록과 ID를 하이브리드 검색으로 반환합니다.")]
    public async Task<IReadOnlyList<KnowledgeSummary>> GetArchitectureNote(
        [Description("검색할 아키텍처 주제 또는 키워드 (비어 있으면 최근 노트 반환)")] string topic,
        [Description("최대 반환 개수 (기본 5, 최대 10)")] int limit = 5,
        CancellationToken ct = default)
    {
        var clamped = Math.Clamp(limit, 1, 10);
        if (string.IsNullOrWhiteSpace(topic))
        {
            return await repository.GetRecentAsync(kind: "note", sinceDays: 3650, limit: clamped, ct: ct);
        }

        if (embeddingProvider is not null && repository.VectorEnabled)
        {
            var queryVec = await embeddingProvider.EmbedQueryAsync(topic, ct);
            return await repository.SearchHybridAsync(topic, queryVec, kind: "note", limit: clamped, ct: ct);
        }

        return await repository.SearchAsync(topic, kind: "note", limit: clamped, ct: ct);
    }

    [McpServerTool(Name = "add_note", Idempotent = true, Destructive = false, OpenWorld = false)]
    [Description("개발 중 도출한 아키텍처 결정(ADR)이나 트러블슈팅 노트를 로컬 지식 DB(kind='note')에 즉시 영구 저장하고 벡터 색인을 갱신합니다.")]
    public async Task<AddedNoteResult> AddNote(
        [Description("노트 제목 (결정적 슬러그 ID 생성에 사용)")] string title,
        [Description("마크다운 본문 내용")] string body_md,
        [Description("선택 쉼표 구분 태그 (예: adr,sqlite,dotnet)")] string? tags = null,
        CancellationToken ct = default)
    {
        var normalizedTitle = TextFormatting.CollapseWhitespace(title);
        if (string.IsNullOrEmpty(normalizedTitle))
        {
            throw new ArgumentException("Title must not be empty.", nameof(title));
        }

        var now = DateTimeOffset.UtcNow;
        var id = $"note:{TextFormatting.Slugify(normalizedTitle)}";
        var normalizedTags = string.IsNullOrWhiteSpace(tags) ? "note,adr" : TextFormatting.CollapseWhitespace(tags);
        var summary = TextFormatting.ExtractSummaryFromMarkdown(body_md, normalizedTitle);

        var doc = new KnowledgeDocument(
            Id: id,
            Kind: "note",
            Title: normalizedTitle,
            SourceUrl: null,
            PublishedAt: now,
            OneLineSummary: summary,
            Tags: normalizedTags,
            BodyMd: body_md,
            CollectedAt: now);

        await repository.UpsertAsync(doc, ct);

        if (embeddingProvider is not null && repository.VectorEnabled)
        {
            var embeddingText = LocalOnnxEmbeddingProvider.BuildDocumentEmbeddingText(doc);
            var vec = await embeddingProvider.EmbedPassageAsync(embeddingText, ct);
            await repository.UpsertVectorAsync(id, vec, ct);
        }

        return new AddedNoteResult(
            Id: id,
            Title: normalizedTitle,
            PublishedAt: KnowledgeRepository.FormatUtc(now),
            OneLineSummary: summary,
            Tags: normalizedTags);
    }
}
