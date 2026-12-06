# KnowledgeMcp

> **운영비 ₩0 · 단일 바이너리 로컬 Knowledge MCP 서버**  
> **.NET 11 (C# 14)** + **SQLite WAL / FTS5 (`trigram` + 2글자 `LIKE` 폴백)** + **`sqlite-vec`** + **로컬 다국어 ONNX 임베딩(`multilingual-e5-small`)** 기반 하이브리드 RRF(Reciprocal Rank Fusion) 검색 서버입니다.

**Antigravity**, **Gemini CLI**, **Claude Code / Desktop** 등 STDIO MCP 클라이언트에서 다음을 해결하기 위해 설계했습니다.
- **개인 아키텍처 결정(ADR) · 트러블슈팅 노트**와 **매일 갱신되는 최신 IT/AI 기술 레이더**(Hacker News, GitHub 트렌드, MCP/스킬 저장소, 주요 프레임워크 릴리스)를 단일 SQLite 파일 하나로 통합 관리합니다.
- **3단계 점진적 조회(Progressive Disclosure)**로 에이전트 토큰 소비를 최소화합니다: `search_tech_radar`(240자 요약, `limit <= 10`) → `headings` 목차 확인 → `get_item(id, section)`으로 필요한 `##` 섹션만 발췌.
- **한국어 + 영문 + 코드 식별자**(`낚시`, `C#`, `google-gemini/gemini-cli`, 키워드가 겹치지 않는 한국어 의미 질의)를 Docker·외부 DB·유료 임베딩 API 키 없이 **완전 로컬(₩0)**로 검색합니다.

---

## 주요 기능

- **키워드 + 시맨틱 하이브리드 검색 (RRF, $k=60$)**
  - **키워드 검색:** SQLite `external-content` FTS5(`tokenize='trigram'`) + 자동 동기화 트리거 3종 + 특수문자 구문 이스케이프 + 1~2글자 질의(`AI`, `C#`, `낚시`, `캠핑`)용 파라미터화 `LIKE` 폴백.
  - **시맨틱 검색:** 네이티브 `sqlite-vec`(`vec0.dll` / `vec0.dylib` / `vec0.so`, 384차원 코사인 KNN) + 지연 로드(Lazy Init) 로컬 양자화 ONNX 모델(`Microsoft.ML.OnnxRuntime` + `Microsoft.ML.Tokenizers`). `vec0` 확장이나 ONNX 모델이 없으면 FTS5 모드로 자동 폴백됩니다.
- **토큰 절약 3단계 조회 & UTF-8 한글 직렬화**
  - 목록 조회 툴은 메타데이터와 `one_line_summary`(최대 240자, 본문 제외)만 반환하며 `limit`을 `1..10`으로 제한합니다.
  - `get_item(id, section?)`은 문서의 `headings` 목차를 함께 반환하고, `section` 지정 시 해당 `##`/`###` 섹션만 발췌합니다(전문 조회 시 32,000자 하드 캡).
  - `UnsafeRelaxedJsonEscaping` 적용으로 한글이 `\uXXXX`로 이스케이프되지 않고 UTF-8 원문 그대로 직렬화되어 한글 토큰을 약 70% 절감합니다.
- **LLM 비용 ₩0 수집기 3종 + 마크다운 노트 임포터**
  - `HnAlgoliaCollector` (`kind='hn'`) — Hacker News 프론트페이지
  - `GitHubSearchCollector` (`kind='trend'`, `kind='skill'`) — 최근 7일 인기 저장소 + `topic:mcp` / `topic:agent-skills`
  - `GitHubReleaseCollector` (`kind='release'`) — 주요 프레임워크/도구 릴리스 노트
  - `MarkdownNoteImporter` (`kind='note'`) — 로컬 `*.md` ADR 폴더 재귀 임포트(프론트매터 `tags:` 지원)

---

## 빠른 시작 (OS별 사전 빌드 릴리스)

[**GitHub Releases**](https://github.com/tjdskaqks/knowledge-mcp/releases)에서 사용 중인 OS에 맞는 아카이브를 다운로드하세요.

| 플랫폼 | 릴리스 파일 | 동봉된 `sqlite-vec` 확장 |
| :--- | :--- | :--- |
| **macOS Apple Silicon (M1~M4 Pro)** | `knowledge-mcp-<tag>-osx-arm64.tar.gz` | `vec0.dylib` |
| **Windows x64** | `knowledge-mcp-<tag>-win-x64.zip` | `vec0.dll` |
| **Linux x64** | `knowledge-mcp-<tag>-linux-x64.tar.gz` | `vec0.so` |

### macOS (Apple Silicon / M4 Pro)

```bash
mkdir -p ~/.knowledge-mcp/models/multilingual-e5-small
tar -xzf knowledge-mcp-v1.0.0-osx-arm64.tar.gz -C ~/.knowledge-mcp
chmod +x ~/.knowledge-mcp/KnowledgeMcp
xattr -dr com.apple.quarantine ~/.knowledge-mcp

# (선택 · 시맨틱 하이브리드 검색용) 로컬 multilingual-e5-small ONNX 모델 다운로드 (~123 MB)
curl -L -o ~/.knowledge-mcp/models/multilingual-e5-small/model_quantized.onnx \
  https://huggingface.co/Xenova/multilingual-e5-small/resolve/main/onnx/model_quantized.onnx
curl -L -o ~/.knowledge-mcp/models/multilingual-e5-small/sentencepiece.bpe.model \
  https://huggingface.co/Xenova/multilingual-e5-small/resolve/main/sentencepiece.bpe.model

# 초기 데이터 수집 및 벡터 색인 생성
~/.knowledge-mcp/KnowledgeMcp collect --db ~/.knowledge-mcp/knowledge.sqlite
```

### Windows (PowerShell)

```powershell
Expand-Archive knowledge-mcp-v1.0.0-win-x64.zip -DestinationPath "$env:USERPROFILE\.knowledge-mcp" -Force

# (선택 · 시맨틱 하이브리드 검색용) 로컬 multilingual-e5-small ONNX 모델 다운로드 (~123 MB)
$modelDir = "$env:USERPROFILE\.knowledge-mcp\models\multilingual-e5-small"
New-Item -ItemType Directory -Force -Path $modelDir | Out-Null
Invoke-WebRequest -Uri "https://huggingface.co/Xenova/multilingual-e5-small/resolve/main/onnx/model_quantized.onnx" -OutFile "$modelDir\model_quantized.onnx"
Invoke-WebRequest -Uri "https://huggingface.co/Xenova/multilingual-e5-small/resolve/main/sentencepiece.bpe.model" -OutFile "$modelDir\sentencepiece.bpe.model"

# 초기 데이터 수집 및 벡터 색인 생성
& "$env:USERPROFILE\.knowledge-mcp\KnowledgeMcp.exe" collect --db "$env:USERPROFILE\.knowledge-mcp\knowledge.sqlite"
```

---

## 로컬 ONNX 임베딩 모델 비교 및 추천 (2026 기준)

기본 내장 어댑터(`LocalOnnxEmbeddingProvider`)는 **초경량 CPU 실행과 즉시 기동**을 위해 `multilingual-e5-small`을 사용합니다. 문서 규모와 하드웨어 사양에 따라 `IEmbeddingProvider` 어댑터를 교체하고 `KnowledgeMcp embed --reindex`로 전환할 수 있습니다.

| 모델 | 세대 / 크기 (양자화 기준) | 한국어·코드 검색 품질 | 로컬 CPU 부담 | 추천 시나리오 |
| :--- | :--- | :---: | :---: | :--- |
| **`multilingual-e5-small`** *(기본 내장)* | 2024 / 118M (~123 MB, 384차원) | 중상 (FTS5 보조용 충분) | **매우 낮음** (100건 ~12초) | 일반 노트북 CPU · 100~500건 규모 개인 지식 DB |
| **`EmbeddingGemma-300M`** *(Google)* | **2025~2026** / ~300M (~200~300 MB) | **상** (다국어·코드 균형) | 낮음~중간 | Matryoshka(768→384/256차원) 지원 · 경량 차세대 업그레이드 1순위 |
| **`Qwen3-Embedding-0.6B`** | **2025~2026** / ~600M (~500 MB+, RAM ~1.2 GB) | **최상** (한국어 RAG 1티어) | 중간 (Apple Silicon M4 Pro 쾌적) | 32K 긴 컨텍스트 · 문서 수천 건 이상 고품질 한국어 시맨틱 검색 |
| **`BGE-M3`** | 2024 / 568M (~1.1 GB) | 상 | 높음 | Dense+Sparse+ColBERT 복합 파이프라인 필요 시 (단일 벡터 용도엔 과함) |

---

## MCP 클라이언트 연동 설정

### Antigravity / Claude Desktop (`mcp_config.json`)

**macOS / Linux:**
```json
{
  "mcpServers": {
    "knowledge": {
      "command": "/Users/<you>/.knowledge-mcp/KnowledgeMcp",
      "args": ["serve", "--db", "/Users/<you>/.knowledge-mcp/knowledge.sqlite"]
    }
  }
}
```

**Windows:**
```json
{
  "mcpServers": {
    "knowledge": {
      "command": "C:\\Users\\<you>\\.knowledge-mcp\\KnowledgeMcp.exe",
      "args": ["serve", "--db", "C:\\Users\\<you>\\.knowledge-mcp\\knowledge.sqlite"]
    }
  }
}
```

### Gemini CLI

```bash
# macOS / Linux
gemini mcp add -s user --trust knowledge "$HOME/.knowledge-mcp/KnowledgeMcp" -- serve --db "$HOME/.knowledge-mcp/knowledge.sqlite"
```

```powershell
# Windows
gemini mcp add -s user --trust knowledge "$env:USERPROFILE\.knowledge-mcp\KnowledgeMcp.exe" -- serve --db "$env:USERPROFILE\.knowledge-mcp\knowledge.sqlite"
```

---

## CLI 명령어

```bash
# STDIO MCP 서버 실행 (기본 DB: ~/.knowledge-mcp/knowledge.sqlite 또는 KNOWLEDGE_MCP_DB 환경변수)
KnowledgeMcp serve [--db <path>]

# HN + GitHub 트렌드/스킬 + 릴리스 수집 (멱등 upsert + 신규 문서 자동 벡터화)
KnowledgeMcp collect [--db <path>]

# 로컬 마크다운 ADR/노트 폴더 재귀 임포트 (멱등 upsert + 자동 벡터화)
KnowledgeMcp import-notes <dir> [--db <path>]

# 벡터가 없는 문서 일괄 임베딩 백필 (--reindex 옵션으로 전체 재색인)
KnowledgeMcp embed [--db <path>] [--reindex]
```

> **사내 망 / MCP 제한 환경 팁:** 외부 API 수집(`collect`)이 막힌 환경에서는 사내 마크다운 ADR/문서 폴더만 `import-notes`로 적재해 로컬 전용 지식 베이스로 활용할 수 있습니다.

---

## MCP Tools (5종)

| Tool 이름 | 입력 파라미터 | 설명 |
| :--- | :--- | :--- |
| `search_tech_radar` | `query`, `kind?`, `limit=5` (최대 10) | FTS5 + `sqlite-vec` 하이브리드 RRF 검색 후 ID와 240자 이내 요약 목록 반환(본문 제외) |
| `get_item` | `id`, `section?` | 문서 본문(최대 32,000자), 헤딩 목차(`headings`), 태그, 출처 URL 반환 (`section` 지정 시 해당 `##`/`###` 섹션만 발췌) |
| `get_recent` | `kind?`, `since_days=7`, `limit=10` | 최근 수집·저장된 항목 요약 목록을 최신순 반환 |
| `get_architecture_note` | `topic`, `limit=5` | `kind='note'` 범위의 개인 ADR/트러블슈팅 노트 하이브리드 검색 (`topic`이 비어 있으면 최근 노트 반환) |
| `add_note` | `title`, `body_md`, `tags?` | 의사결정·트러블슈팅 노트를 결정적 슬러그 ID로 저장하고 벡터 색인을 즉시 갱신 |

허용되는 `kind` 값: `trend`, `hn`, `release`, `skill`, `note` (그 외 오타 입력 시 허용 목록 안내 예외 반환).

---

## 소스에서 직접 빌드

[.NET 11 SDK](https://dotnet.microsoft.com/download)가 필요합니다.

```bash
# 전체 단위 · sqlite-vec · ONNX · STDIO E2E 테스트 실행
dotnet test KnowledgeMcp.sln

# OS별 Self-contained Single-file 배포 빌드
dotnet publish src/KnowledgeMcp/KnowledgeMcp.csproj -c Release -r osx-arm64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ./dist/osx-arm64
dotnet publish src/KnowledgeMcp/KnowledgeMcp.csproj -c Release -r win-x64   --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ./dist/win-x64
dotnet publish src/KnowledgeMcp/KnowledgeMcp.csproj -c Release -r linux-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -o ./dist/linux-x64
```

## 라이선스

[MIT](LICENSE)
