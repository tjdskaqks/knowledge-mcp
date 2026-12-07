# KnowledgeMcp

> **운영비 ₩0 · 단일 바이너리 로컬 Knowledge + OpenMemory-Lite MCP 서버**  
> **.NET 11 (C# 14)** + **SQLite WAL / FTS5 (`trigram` + 2글자 `LIKE` 폴백)** + **`sqlite-vec`** + **로컬 다국어 ONNX 임베딩(`multilingual-e5-small`)** 기반 하이브리드 RRF(Reciprocal Rank Fusion) 검색 및 **멀티 에이전트 공유 메모리** 서버입니다.

**Antigravity**, **Codex CLI**, **Claude Code / Desktop**, **Gemini CLI** 등 여러 STDIO MCP 클라이언트가 **단일 SQLite WAL 파일(`knowledge.sqlite`)**을 동시에 공유하며 다음을 해결합니다.
- **정제된 지식·ADR + 일일 기술 레이더 (`knowledge_docs`):** Hacker News, GitHub 트렌드, MCP/스킬 저장소, 주요 프레임워크 릴리스, 개인 ADR 노트를 3단계 점진적 조회(`240자 요약` → `headings` 목차 → `get_item(id, section)` 발췌)로 최소 토큰 소비.
- **₩0 경량 멀티 에이전트 공유 메모리 (`agent_memories`, OpenMemory-Lite):** Python·Docker·외부 벡터 DB·요약용 추가 LLM API 호출 없이, 호스트 에이전트가 핵심 사실(`preference`, `decision`, `gotcha`, `handoff`, `todo`)을 저장하고 로컬 ONNX 벡터로 **자동 중복 병합(`distance < 0.08`)** 및 **정책 충돌 힌트(`0.08..0.22`)**, **단기 인계 자동 만료(TTL 14일)**까지 처리합니다.
- **노이즈 오염 0% 물리적 테이블 분리:** `knowledge_docs`와 `agent_memories`가 물리적으로 분리된 FTS5/`vec0` 테이블을 사용하므로 작업 기억이 기술 레이더 검색 품질을 오염시키지 않습니다.

---

## 주요 기능

- **키워드 + 시맨틱 하이브리드 검색 (RRF, $k=60$)**
  - **키워드:** SQLite `external-content` FTS5(`tokenize='trigram'`) + 자동 동기화 트리거 3종 + 특수문자 구문 이스케이프 + 1~2글자 질의(`AI`, `C#`, `낚시`, `캠핑`)용 파라미터화 `LIKE` 폴백.
  - **시맨틱:** 네이티브 `sqlite-vec`(`vec0.dll` / `vec0.dylib` / `vec0.so`, 384차원 코사인 KNN) + 지연 로드(Lazy Init) 로컬 양자화 ONNX 모델(`Microsoft.ML.OnnxRuntime` + `Microsoft.ML.Tokenizers`). 확장/모델 부재 시 FTS5 모드로 자동 폴백.
- **경량 OpenMemory 계층 (`remember` / `recall` / `get_project_context` / `forget`)**
  - **비용 ₩0 자동 중복 병합 & 충돌 힌트:** 동일 프로젝트·카테고리 내 코사인 거리 `< 0.08` 기억은 자동 갱신 병합, `0.08 ~ 0.22` 유사 기억은 기존 목록과 `supersede_id` 안내 힌트 반환.
  - **원샷 세션 브리핑 (`get_project_context`):** 새 세션 시작 시 1회 호출만으로 전역 사용자 선호(`global`) + 해당 프로젝트 활성 `handoff`/`todo` + 핵심 `decision`/`gotcha`를 즉시 복원.
  - **자동 수명 관리:** `handoff`/`todo`는 기본 14일 TTL 후 `agent_memories`와 `agent_memories_vec`에서 자동 정리.
- **토큰 절약 3단계 조회 & UTF-8 한글 직렬화**
  - 목록 툴은 240자 이내 요약 + `limit <= 10`만 반환, `get_item(id, section?)`은 헤딩 목차(`headings`)와 요청 섹션만 발췌(전문 32,000자 하드 캡).
  - `UnsafeRelaxedJsonEscaping` 적용으로 한글 `\uXXXX` 이스케이프 제거(~70% 토큰 절감).
- **LLM 비용 ₩0 수집기 3종 + 마크다운 ADR 임포터**
  - `HnAlgoliaCollector` (`hn`), `GitHubSearchCollector` (`trend`, `skill`), `GitHubReleaseCollector` (`release`), `MarkdownNoteImporter` (`note`).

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
tar -xzf knowledge-mcp-v1.1.0-osx-arm64.tar.gz -C ~/.knowledge-mcp
chmod +x ~/.knowledge-mcp/KnowledgeMcp
xattr -dr com.apple.quarantine ~/.knowledge-mcp

# (선택 · 시맨틱 하이브리드 검색 & 벡터 중복 병합용) 로컬 multilingual-e5-small ONNX 다운로드 (~123 MB)
curl -L -o ~/.knowledge-mcp/models/multilingual-e5-small/model_quantized.onnx \
  https://huggingface.co/Xenova/multilingual-e5-small/resolve/main/onnx/model_quantized.onnx
curl -L -o ~/.knowledge-mcp/models/multilingual-e5-small/sentencepiece.bpe.model \
  https://huggingface.co/Xenova/multilingual-e5-small/resolve/main/sentencepiece.bpe.model

# 초기 데이터 수집 및 벡터 색인 생성
~/.knowledge-mcp/KnowledgeMcp collect --db ~/.knowledge-mcp/knowledge.sqlite
```

### Windows (PowerShell)

```powershell
Expand-Archive knowledge-mcp-v1.1.0-win-x64.zip -DestinationPath "$env:USERPROFILE\.knowledge-mcp" -Force

# (선택 · 시맨틱 하이브리드 검색 & 벡터 중복 병합용) 로컬 multilingual-e5-small ONNX 다운로드 (~123 MB)
$modelDir = "$env:USERPROFILE\.knowledge-mcp\models\multilingual-e5-small"
New-Item -ItemType Directory -Force -Path $modelDir | Out-Null
Invoke-WebRequest -Uri "https://huggingface.co/Xenova/multilingual-e5-small/resolve/main/onnx/model_quantized.onnx" -OutFile "$modelDir\model_quantized.onnx"
Invoke-WebRequest -Uri "https://huggingface.co/Xenova/multilingual-e5-small/resolve/main/sentencepiece.bpe.model" -OutFile "$modelDir\sentencepiece.bpe.model"

# 초기 데이터 수집 및 벡터 색인 생성
& "$env:USERPROFILE\.knowledge-mcp\KnowledgeMcp.exe" collect --db "$env:USERPROFILE\.knowledge-mcp\knowledge.sqlite"
```

---

## 멀티 에이전트 MCP 연동 설정

SQLite WAL 모드 덕분에 **Antigravity · Codex CLI · Claude Code · Gemini CLI**가 동시에 같은 `knowledge.sqlite`를 공유할 수 있습니다.

### 1. OpenAI Codex CLI (`~/.codex/config.toml`)

```toml
# macOS / Linux
[mcp_servers.knowledge]
command = "/Users/<you>/.knowledge-mcp/KnowledgeMcp"
args = ["serve", "--db", "/Users/<you>/.knowledge-mcp/knowledge.sqlite"]
```

```toml
# Windows
[mcp_servers.knowledge]
command = "C:\\Users\\<you>\\.knowledge-mcp\\KnowledgeMcp.exe"
args = ["serve", "--db", "C:\\Users\\<you>\\.knowledge-mcp\\knowledge.sqlite"]
```

### 2. Antigravity / Claude Desktop (`mcp_config.json`)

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

### 3. Gemini CLI

```bash
# macOS / Linux
gemini mcp add -s user --trust knowledge "$HOME/.knowledge-mcp/KnowledgeMcp" -- serve --db "$HOME/.knowledge-mcp/knowledge.sqlite"
```

```powershell
# Windows
gemini mcp add -s user --trust knowledge "$env:USERPROFILE\.knowledge-mcp\KnowledgeMcp.exe" -- serve --db "$env:USERPROFILE\.knowledge-mcp\knowledge.sqlite"
```

### 멀티 에이전트 자동 기억 공유를 위한 2줄 지침 (`AGENTS.md` / `CLAUDE.md` / `user_rules`)

```markdown
1. 새 세션에서 프로젝트 작업을 시작할 때 `knowledge` MCP의 `get_project_context(project="현재프로젝트명")`을 먼저 호출해 전역 선호와 직전 인계 사항을 확인한다.
2. 작업 중 확인된 사용자 선호(`preference`), 핵심 결정(`decision`), 실무 함정(`gotcha`), 다음 세션 인계(`handoff`)는 `remember`로 1~2문장 이내로 기록한다.
```

---

## 로컬 ONNX 임베딩 모델 비교 및 추천 (2026 기준)

기본 내장 어댑터(`LocalOnnxEmbeddingProvider`)는 **초경량 CPU 실행과 즉시 기동**을 위해 `multilingual-e5-small`을 사용합니다. 문서 규모와 하드웨어 사양에 따라 `IEmbeddingProvider` 어댑터를 교체하고 `KnowledgeMcp embed --reindex`로 전환할 수 있습니다.

| 모델 | 세대 / 크기 (양자화 기준) | 한국어·코드 검색 품질 | 로컬 CPU 부담 | 추천 시나리오 |
| :--- | :--- | :---: | :---: | :--- |
| **`multilingual-e5-small`** *(기본 내장)* | 2024 / 118M (~123 MB, 384차원) | 중상 (FTS5 보조용 충분) | **매우 낮음** (100건 ~12초) | 일반 노트북 CPU · 100~500건 규모 개인 지식 DB |
| **`EmbeddingGemma-300M`** *(Google)* | **2025~2026** / ~300M (~200~300 MB) | **상** (다국어·코드 균형) | 낮음~중간 | Matryoshka(768→384/256차원) 지원 · 경량 차세대 업그레이드 1순위 |
| **`Qwen3-Embedding-0.6B`** | **2025~2026** / ~600M (~500 MB+, RAM ~1.2 GB) | **최상** (한국어 RAG 1티어) | 중간 (Apple Silicon M4 Pro 쾌적) | 32K 긴 컨텍스트 · 문서 수천 건 이상 고품질 한국어 시맨틱 검색 |
| **`BGE-M3`** | 2024 / 568M (~1.1 GB) | 상 | 높음 | Dense+Sparse+ColBERT 복합 파이프라인 필요 시 |

---

## MCP Tools (총 9종)

### 지식 & 기술 레이더 (`knowledge_docs` — 5종)
| Tool 이름 | 입력 파라미터 | 설명 |
| :--- | :--- | :--- |
| `search_tech_radar` | `query`, `kind?`, `limit=5` (최대 10) | FTS5 + `sqlite-vec` 하이브리드 RRF 검색 후 ID와 240자 이내 요약 목록 반환(본문 제외) |
| `get_item` | `id`, `section?` | 문서 본문(최대 32,000자), 헤딩 목차(`headings`), 태그, URL 반환 (`section` 지정 시 해당 `##`/`###` 섹션만 발췌) |
| `get_recent` | `kind?`, `since_days=7`, `limit=10` | 최근 수집·저장된 항목 요약 목록을 최신순 반환 |
| `get_architecture_note` | `topic`, `limit=5` | `kind='note'` 범위의 개인 ADR/트러블슈팅 노트 하이브리드 검색 |
| `add_note` | `title`, `body_md`, `tags?` | 긴 마크다운 ADR/트러블슈팅 노트를 결정적 슬러그 ID로 저장하고 벡터 색인 갱신 |

### 멀티 에이전트 공유 메모리 (`agent_memories` — 4종)
| Tool 이름 | 입력 파라미터 | 설명 |
| :--- | :--- | :--- |
| `remember` | `fact`, `category`, `project?`, `supersede_id?`, `ttl_days?`, `slot?` | 핵심 기억 1건(최대 500자) 저장 + 자동 벡터 중복 병합/충돌 힌트 + `slot` 지정 시 `mem:{project}:{category}:{slot}` 원자적 덮어쓰기 (`preference` \| `decision` \| `gotcha` \| `handoff` \| `todo` \| `checkpoint`) |
| `recall` | `query`, `project?`, `category?`, `limit=5` | FTS5 + `sqlite-vec` 하이브리드(RRF) 기억 검색 (`project` 지정 시 해당 프로젝트 + `global` 함께 조회) |
| `get_project_context` | `project`, `limit_per_section=5` | 새 세션 시작 및 `/compact` 직후 원샷 브리핑(`activeCheckpoints` 최상단 + 전역 선호 + 활성 인계/TODO + 프로젝트 결정/함정) |
| `forget` | `id` | 완료·폐기된 기억·체크포인트를 테이블과 `vec0` 색인에서 즉시 삭제 |

---

## 자율 `/goal` 실행 가드레일 플러그인 (`plugins/solo-goal-harness`)

장기 자율 실행(`/goal`) 시 발생하는 무샌드박스 파괴적 명령 위험, 무한 재시도·야간 토큰 폭주, 테스트 스킵(Verifier Theater), 단일 컨텍스트 $O(N^2)$ Context Rot을 결정론적으로 차단하기 위한 Antigravity 네이티브 플러그인이 저장소에 함께 포함되어 있습니다.

- **설치 방법 (Windows / macOS Apple Silicon 공통)**: `plugins/solo-goal-harness` 폴더를 `~/.gemini/config/plugins/solo-goal-harness`로 복사하면 재시작 없이 즉시 로드됩니다.
- **스마트 기본값(`balanced` 프리셋) & 선택 옵션**:
  - **일반 대화 세션**: 파괴적 명령은 완전 차단 대신 원클릭 확인(`force_ask`), 워크스페이스 외부 쓰기는 `allow`로 일상 작업 마찰 최소화.
  - **활성 `/goal` 자율 세션**: 파괴적 명령·테스트 `Skip`은 `deny`, 워크스페이스·아티팩트 외부 쓰기는 `force_ask`, 동일 명령 3회 실패/연속 오류 8회/턴당 60회 호출 서킷 브레이커, `Stop` 원장·`verifyCommand` 검증 게이트 자동 적용.
  - **원클릭 프리셋·개별 토글**: `python ./scripts/goal_guard.py config --preset <balanced|strict|permissive>` 또는 `--set antiTestSkip=force_ask stopVerify=false maxIdenticalFailures=0`로 트레이드오프 항목을 언제든 선택·해제할 수 있습니다(상세 옵션 표: [`plugins/solo-goal-harness/README.md`](plugins/solo-goal-harness/README.md)).

---

## CLI 명령어 및 소스 빌드

```bash
# STDIO MCP 서버 실행 (기본 DB: ~/.knowledge-mcp/knowledge.sqlite 또는 KNOWLEDGE_MCP_DB)
KnowledgeMcp serve [--db <path>]

# HN + GitHub 트렌드/스킬 + 릴리스 수집 (멱등 upsert + 신규 문서 자동 벡터화)
KnowledgeMcp collect [--db <path>]

# 로컬 마크다운 ADR/노트 폴더 재귀 임포트 (멱등 upsert + 자동 벡터화)
KnowledgeMcp import-notes <dir> [--db <path>]

# 벡터가 없는 문서·메모리 일괄 임베딩 백필 (--reindex 옵션으로 전체 재색인)
KnowledgeMcp embed [--db <path>] [--reindex]

# 전체 단위 · sqlite-vec · ONNX · 9개 Tool STDIO E2E 테스트 (requires .NET 11 SDK)
dotnet test KnowledgeMcp.sln
```

## 변경 이력 (Changelog)

### `v1.2.0` — 자율 `/goal` 체크포인트 슬롯 & Solo Goal Harness 플러그인
- **신규 MCP 툴 0개(Zero Tool Bloat) `/goal` 체크포인트 지원**: `remember`에 `checkpoint` 카테고리(기본 TTL 7일)와 `slot` 파라미터를 추가해 `mem:{project}:{category}:{slot}` ID로 이전 체크포인트를 단 1회 호출로 원자적 덮어쓰기(`status: "updated_slot"`)
- **컴팩션·크로스 에이전트 원샷 복원**: `get_project_context` 최상단에 `activeCheckpoints` 섹션을 배치해 `/compact` 직후나 에이전트 전환 시 약 150토큰으로 현재 `/goal` 진행 상태 즉시 복원
- **Poka-Yoke 검증 순서 및 어노테이션 하드닝**: `remember`에서 ONNX 임베딩 연산 **이전**에 길이(500자)·카테고리 검증 수행, 9개 전체 Tool에 `OpenWorld = false` 명시, `GitHubReleaseCollector` 기본 목록에 `modelcontextprotocol/csharp-sdk` 추가 (테스트 38/38 통과)
- **`plugins/solo-goal-harness` 번들 추가**: Antigravity 네이티브 `hooks.json`(`PreToolUse` 파괴적 명령/테스트 스킵 차단, `PostToolUse`+`PreInvocation` 서킷 브레이커, `Stop` 원장·`verifyCommand` 검증 게이트) + `goal-harness` 서브에이전트 슬라이스 격리 스킬 제공

### `v1.1.0` — OpenMemory-Lite 멀티 에이전트 공유 메모리 통합
- **멀티 에이전트 공유 메모리 Tool 4종 추가**: `remember`, `recall`, `get_project_context`, `forget` (총 9개 MCP Tool 제공)
- **물리적 테이블 분리**: `agent_memories` / `agent_memories_fts` / `agent_memories_vec`를 기술 레이더(`knowledge_docs`)와 분리하여 검색 결과 오염 방지
- **₩0 로컬 ONNX 중복 병합 & 충돌 힌트**: 별도 LLM 추출 호출 없이 벡터 코사인 거리 기반으로 중복 기억 자동 병합(`distance < 0.08`) 및 유사/충돌 후보 힌트(`0.08 <= distance < 0.22`) 반환
- **자동 TTL 정리 & 명시적 대체**: `handoff`/`todo` 카테고리 기본 14일 TTL(`expires_at`) 자동 만료 정리 및 `supersede_id`를 통한 기존 기억 교체 지원
- **안전성·성능 개선**: `FrozenSet<string>` 기반 Poka-Yoke 입력 검증(`category` 화이트리스트, `fact` 500자 상한), `[JsonSerializable]` Source Generator 확장, `KnowledgeMcp embed`의 메모리 벡터 일괄 백필 지원
- **문서화 & CI 최신화**: 한국어 `README.md`(Codex CLI `config.toml` · Antigravity · Claude Code · Gemini CLI 멀티 에이전트 공유 설정, 2줄 `AGENTS.md` 규칙, 로컬 ONNX 모델 추천 표) 및 GitHub Actions(`checkout@v7`, `setup-dotnet@v6`, `upload-artifact@v7`, `download-artifact@v8`, `action-gh-release@v3`) 업그레이드

### `v1.0.0` — 초기 릴리스
- **`.NET 11` 단일 바이너리 STDIO MCP 서버**: 지식·기술 레이더 Tool 5종(`search_tech_radar`, `get_item`, `get_recent`, `get_architecture_note`, `add_note`)
- **로컬 ₩0 하이브리드 검색**: SQLite WAL + FTS5(`trigram` + 2글자 이하 `LIKE` 폴백) + `sqlite-vec` + 로컬 ONNX(`multilingual-e5-small`) RRF 결합 검색
- **토큰 절약형 문서 조회**: 검색 요약 240자 상한, `get_item(id, section?)`의 마크다운 `##`/`###` 섹션 발췌(코드 블록 내부 무시) 및 `headings` 목차 반환
- **수집기 3종 & 노트 임포트**: HN Algolia, GitHub Search, GitHub Releases 수집(`collect`) 및 로컬 마크다운 노트 재귀 임포트(`import-notes`)
- **OS별 자동 릴리스 빌드**: `win-x64`, `osx-arm64`(Apple Silicon), `linux-x64` 바이너리 + `sqlite-vec` 네이티브 라이브러리 패키징

---

## 라이선스

[MIT](LICENSE)
