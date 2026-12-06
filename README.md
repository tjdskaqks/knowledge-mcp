# KnowledgeMcp

로컬 SQLite WAL + FTS5(`trigram` + 2글자 `LIKE` 폴백) 기반의 경량 `.NET 11` (C# 14) STDIO MCP 서버입니다.  
매일 수집되는 Hacker News, GitHub 트렌딩/스킬 저장소, 주요 프레임워크 릴리스, 개인 아키텍처 노트(ADR)를 Gemini CLI 및 Antigravity에서 최소 토큰(2단계 조회)으로 실시간 검색·저장할 수 있습니다.

## 주요 기능

- **한국어 + 시맨틱 하이브리드 검색:** `external-content` FTS5(`tokenize='trigram'`) + 1~2글자 `LIKE` 폴백 + **`sqlite-vec` (`vec0.dll` v0.1.9)** + 로컬 ONNX **`multilingual-e5-small`** (384차원, API 비용 ₩0) **RRF(Reciprocal Rank Fusion)** 융합 검색
- **토큰 절약 2단계 조회 + UTF-8 한글 직렬화:** 목록 조회 시 `one_line_summary`(최대 240자)와 메타데이터만 반환(`limit <= 10`), 본문(`body_md`)은 `get_item(id, section?)`으로 단건/섹션 발췌 조회. `UnsafeRelaxedJsonEscaping` 적용으로 `\uXXXX` 이스케이프 제거
- **LLM 비용 ₩0 수집기 3종 + 마크다운 임포터:**
  - `HnAlgoliaCollector` (`kind='hn'`)
  - `GitHubSearchCollector` (`kind='trend'`, `kind='skill'`)
  - `GitHubReleaseCollector` (`kind='release'`: `modelcontextprotocol/specification`, `google-gemini/gemini-cli`, `heygen-com/hyperframes`, `remotion-dev/remotion`)
  - `MarkdownNoteImporter` (`kind='note'`)

## CLI 사용법

```powershell
# STDIO MCP 서버 실행 (기본 DB: %USERPROFILE%\.knowledge-mcp\knowledge.sqlite)
KnowledgeMcp.exe serve --db C:\Users\tjdsk\.knowledge-mcp\knowledge.sqlite

# 최신 IT/AI 트렌드·스킬·릴리스 수집 (멱등 upsert)
KnowledgeMcp.exe collect --db C:\Users\tjdsk\.knowledge-mcp\knowledge.sqlite

# 로컬 마크다운 ADR/노트 폴더 일괄 적재 (재귀 스캔, 멱등 upsert + 자동 벡터화)
KnowledgeMcp.exe import-notes C:\Users\tjdsk\.knowledge-mcp\notes --db C:\Users\tjdsk\.knowledge-mcp\knowledge.sqlite

# 벡터 미생성 문서 일괄 임베딩 백필 (--reindex로 전체 재색인 가능)
KnowledgeMcp.exe embed --db C:\Users\tjdsk\.knowledge-mcp\knowledge.sqlite
```

## MCP Tools (5종)

| Tool | 파라미터 | 설명 |
| :--- | :--- | :--- |
| `search_tech_radar` | `query`, `kind?`, `limit=5` (최대 10) | 키워드·시맨틱 하이브리드 검색 후 ID와 240자 이내 요약 목록 반환 |
| `get_item` | `id`, `section?` | 특정 문서의 전체 마크다운 본문(`body_md`, 최대 32,000자), 헤딩 목차(`headings`), 태그, 출처 URL 반환 (`section` 지정 시 해당 `##`/`###` 섹션만 발췌) |
| `get_recent` | `kind?`, `since_days=7`, `limit=10` | 최근 수집 항목 요약 목록 반환 |
| `get_architecture_note` | `topic`, `limit=5` | `kind='note'` 범위의 개인 ADR/트러블슈팅 노트 요약 및 ID 반환 |
| `add_note` | `title`, `body_md`, `tags?` | 개발 중 얻은 의사결정·트러블슈팅을 즉시 DB에 영구 저장 |

## 빌드 · 테스트 · 배포

```powershell
# 단위 + STDIO E2E 테스트
dotnet test KnowledgeMcp.sln

# Self-contained Single-file 배포 (e_sqlite3 네이티브 라이브러리 포함)
dotnet publish src/KnowledgeMcp/KnowledgeMcp.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o C:\Users\tjdsk\.knowledge-mcp
```
