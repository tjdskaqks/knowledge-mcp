# KnowledgeMcp

[English](README.md) | **한국어**

[![CI](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/ci.yml)
[![Release](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/release.yml/badge.svg)](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/release.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11%20Single%20Binary-512BD4)](https://dotnet.microsoft.com/)
[![MCP Tools](https://img.shields.io/badge/MCP%20Tools-9%20(Zero%20Bloat)-10B981)](#mcp-tools-총-9종-zero-tool-bloat)

> **운영비 ₩0 · 단일 바이너리 로컬 공유 메모리 + 지식 MCP 서버 & 범용 자율 `/goal` 하네스**  
> 단일 SQLite WAL 파일(`knowledge.sqlite`), 로컬 하이브리드 검색(**FTS5 `trigram` + `sqlite-vec` + 양자화 다국어 ONNX**), **Docker·Python·추가 LLM API 비용 ₩0**으로 **Claude Code**, **OpenAI Codex CLI**, **Gemini CLI**, **Antigravity**가 기억과 지식을 실시간 공유합니다.

---

## 30초 1줄 빠른 시작 (Quickstart)

명령어 1줄로 OS별 사전 빌드 단일 바이너리 설치, 다국어 ONNX 임베딩 모델(~123 MB) SHA-256 검증 다운로드, 설치된 MCP 클라이언트 자동 병합(`.bak` 백업 포함), `doctor` 자가 진단까지 완료합니다.

### macOS (Apple Silicon) & Linux (x64 / arm64)
```bash
curl -fsSL https://raw.githubusercontent.com/tjdskaqks/knowledge-mcp/master/scripts/install.sh | bash
```

### Windows (PowerShell)
```powershell
irm https://raw.githubusercontent.com/tjdskaqks/knowledge-mcp/master/scripts/install.ps1 | iex
```

<details>
<summary>선택 설치 플래그 (오프라인 / 드라이런 / 클라이언트 선택)</summary>

```bash
# 실제 파일 수정 없이 변경 예정 설정만 미리보기
~/.knowledge-mcp/KnowledgeMcp setup --dry-run

# 123 MB ONNX 모델 생략하고 초경량 FTS5 모드로만 설치
~/.knowledge-mcp/KnowledgeMcp setup --skip-model

# 특정 클라이언트만 자동 설정 (antigravity, claude, codex, gemini)
~/.knowledge-mcp/KnowledgeMcp setup --clients=claude,codex

# 언제든 DB, sqlite-vec, ONNX 지연시간(ms), 연동 클라이언트 상태 점검
~/.knowledge-mcp/KnowledgeMcp doctor
```
</details>

---

## 왜 KnowledgeMcp인가? (오픈소스 비교)

인기 오픈소스 에이전트 메모리 MCP·자율 하네스의 핵심 장점은 조합하고, 무거운 인프라·토큰 낭비·단일 에이전트 종속 단점은 제거했습니다:

| 핵심 역량 | **KnowledgeMcp `v2.0`** | `claude-mem` | `OpenMemory` / `Mem0` | `Basic Memory` | 기본 `/goal` / Ralph 루프 |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **런타임 무게** | **단일 바이너리(.NET 11) + SQLite 1개** | Node + SQLite + Chroma | Python + Docker + 벡터 DB | Python + SQLite + MD | 프롬프트/셸 루프 |
| **메모리 추출 추가 LLM 비용** | **₩0** (호스트 에이전트 + 로컬 ONNX) | 추가 API 호출 | 매 턴 LLM 추출 비용 | ₩0 | 실패 루프 토큰 폭주 |
| **멀티 에이전트 동시 공유** | **Claude · Codex · Gemini · Antigravity** | Claude 중심 | API 중심 | MCP 클라이언트 | 단일 하네스 |
| **하이브리드 검색 (FTS5+벡터+RRF)** | **지원** (`trigram` + `sqlite-vec` + E5) | 지원 | 벡터 편중 | FTS + 그래프 | 미지원 |
| **토큰 예산 텔레메트리 & 3단계 조회** | **`estTokens` + `headings` + `section`** | 점진적 조회 | 전체 팩트 반환 | 마크다운 조회 | Context Rot |
| **양방향 마크다운 + `[[wikilinks]]`** | **`import-notes` / `export-notes` + `linkedIds`** | 미지원 | 미지원 | 지원 | 미지원 |
| **코드 변경 기반 기억 신선도 감지** | **`related_files` -> `isStale` 자동 표시** | 미지원 | 미지원 | 미지원 | 미지원 |
| **결정론적 자율 실행 가드레일** | **`solo-goal-harness` 플러그인 기본 번들** | 미지원 | 미지원 | 미지원 | 거짓 완료·루프 취약 |

---

## 아키텍처

```mermaid
flowchart LR
    subgraph Clients["멀티 에이전트 MCP 클라이언트 (동시 STDIO 공유)"]
        AG[Antigravity]
        CC[Claude Code]
        CX[Codex CLI]
        GC[Gemini CLI]
    end

    subgraph Engine["KnowledgeMcp v2.0 (단일 바이너리)"]
        MCP["MCP Tool 9종\n(Zero Tool Bloat)"]
        RRF["하이브리드 검색\nFTS5 Trigram + sqlite-vec RRF (k=60)"]
        ONNX["로컬 ONNX Runtime\nmultilingual-e5-small (384d, ₩0)"]
        CLI["CLI: setup · doctor · collect\nimport-notes · export-notes · embed"]
    end

    subgraph Storage["~/.knowledge-mcp/knowledge.sqlite (WAL)"]
        DOCS["knowledge_docs\n(+ FTS5 + vec0)\nADR, 노트, 기술 레이더"]
        MEM["agent_memories\n(+ FTS5 + vec0)\n결정, 함정, 체크포인트"]
        MD["마크다운 볼트\nnotes/*.md <-> [[wikilinks]]"]
    end

    Clients <--> MCP
    MCP --> RRF
    RRF --> ONNX
    RRF --> DOCS
    RRF --> MEM
    CLI <--> DOCS
    CLI <--> MEM
    CLI <--> MD
```

**물리적 테이블 분리 (노이즈 오염 0%):** 정제된 지식·ADR(`knowledge_docs`)과 작업 기억(`agent_memories`)이 별도의 FTS5/`vec0` 테이블을 사용하므로 일시적 작업 기억이 기술 문서 검색 품질을 떨어뜨리지 않습니다.

---

## 핵심 기능 (`v2.0.0`)

- **3단계 점진적 조회 & 토큰 예산 텔레메트리**
  - 목록/검색 응답은 240자 요약과 함께 **`estTokens`(추정 토큰 수)** 및 **`headings`(목차 미리보기)**를 제공해 에이전트가 본문을 열기 전에 비용과 구조를 판단할 수 있습니다.
  - `get_item(id, section?)`은 요청한 `##`/`###` 섹션만 발췌(최대 32,000자)하고, 본문 내 `[[wikilinks]]`(코드 블록 내부 무시)를 파싱한 **`linkedIds`**를 함께 반환합니다.
- **₩0 멀티 에이전트 공유 메모리 (`OpenMemory-Lite`)**
  - 추가 LLM 호출 없이 로컬 ONNX 코사인 거리로 **자동 중복 병합(`distance < 0.08`)** 및 **정책 충돌 힌트(`0.08..0.22`)** 제공.
  - **코드 연동 신선도 감지(`related_files` -> `isStale`):** `remember`에 쉼표로 구분된 관련 소스 파일 경로(`related_files`)를 함께 남기면, 이후 해당 파일이 수정되었을 때 `recall`과 `get_project_context`가 자동으로 `isStale: true`를 표시해 오래된 기억에 속는 문제를 막습니다.
  - **원자적 체크포인트 슬롯:** `remember(..., category="checkpoint", slot="active-goal")`로 단일 슬롯(`mem:{project}:checkpoint:active-goal`, 기본 TTL 7일)을 중복 없이 덮어씁니다.
  - **원샷 세션 브리핑:** `get_project_context(project)` 1회 호출로 `activeCheckpoints`, 전역 선호, 활성 인계/TODO, 핵심 결정/함정을 즉시 복원합니다.
- **양방향 평문 마크다운 볼트 (DB 락인 0%)**
  - `KnowledgeMcp import-notes <dir>`로 마크다운 노트를 임포트하고, `KnowledgeMcp export-notes <out-dir> [--notes-only]`로 YAML frontmatter가 포함된 노트와 프로젝트별 활성 메모리를 언제든 평문 마크다운으로 내보낼 수 있습니다.
- **제로 마찰 설치 & 진단 (`setup` / `doctor`)**
  - `KnowledgeMcp setup`: ONNX 가중치 SHA-256 검증 다운로드, Antigravity/Claude Code/Codex CLI/Gemini CLI 설정 멱등 병합(`.bak` 백업), `solo-goal-harness` 자동 배치.
  - `KnowledgeMcp doctor`: SQLite WAL, `sqlite-vec` 로드 상태, ONNX 임베딩 실측 지연시간(ms), 연동된 클라이언트 상태를 한눈에 진단.
- **한국어·다국어 네이티브 최적화**
  - SQLite FTS5 `trigram` + 1~2글자(`AI`, `C#`, `낚시`) `LIKE` 폴백, `multilingual-e5-small` 벡터 검색, `UnsafeRelaxedJsonEscaping` 적용으로 한글 `\uXXXX` 이스케이프 제거(~70% 토큰 절감).

---

## 멀티 에이전트 수동 연동 설정

`KnowledgeMcp setup`이 설치된 클라이언트를 자동 등록합니다. 직접 설정할 경우 아래를 참고하세요.

### 1. Claude Code
```bash
claude mcp add -s user knowledge -- ~/.knowledge-mcp/KnowledgeMcp serve --db ~/.knowledge-mcp/knowledge.sqlite

# 선택: 범용 자율 실행 하네스 & TDD/메모리 스킬 설치
claude plugin marketplace add tjdskaqks/knowledge-mcp
claude plugin install solo-goal-harness@knowledge-mcp-marketplace
```

### 2. OpenAI Codex CLI (`~/.codex/config.toml`)
```toml
[mcp_servers.knowledge]
command = "/Users/<you>/.knowledge-mcp/KnowledgeMcp" # Windows: C:\\Users\\<you>\\.knowledge-mcp\\KnowledgeMcp.exe
args = ["serve", "--db", "/Users/<you>/.knowledge-mcp/knowledge.sqlite"]
```

### 3. Gemini CLI
```bash
gemini mcp add -s user --trust knowledge "$HOME/.knowledge-mcp/KnowledgeMcp" -- serve --db "$HOME/.knowledge-mcp/knowledge.sqlite"
```

### 4. Antigravity / Claude Desktop (`mcp_config.json`)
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

### 자동 기억 공유를 위한 2줄 규칙 (`AGENTS.md` / `CLAUDE.md` / `GEMINI.md`)
```markdown
1. 새 세션 시작 또는 컨텍스트 압축 직후 `knowledge` MCP의 `get_project_context(project="프로젝트명")`을 먼저 호출해 활성 체크포인트·결정·함정을 복원한다.
2. 작업 중 확인된 `preference`, `decision`, `gotcha`, `handoff`, `checkpoint`는 `remember`로 1~2문장 이내 기록한다(코드 관련 기억은 `related_files` 포함).
```

---

## 번들 범용 자율 `/goal` 하네스 (`plugins/solo-goal-harness`)

저장소와 모든 OS 릴리스 아카이브에 함께 포함된 [`plugins/solo-goal-harness`](plugins/solo-goal-harness/README.ko.md)는 하나의 플러그인 패키지로 **Antigravity · Claude Code · Gemini CLI · Codex CLI**를 모두 지원합니다.

- **듀얼 하네스 결정론적 훅 (`scripts/goal_guard.py`)**
  - `SessionStart`: 컨텍스트 압축/재개 시 활성 목표가 있으면 `.agents/goal-ledger.json` 포인터를 자동 주입(평소에는 완전 무음).
  - `PreToolUse`: 파괴적 명령 방화벽(`git reset --hard`, `rm -rf /`, `git push --force`), 워크스페이스 외부 쓰기 제어, 테스트 스킵 차단(`--no-verify`, `.skip`, `Skip =`).
  - `PostToolUse` + `PreInvocation`: 동일 실패 명령 반복(기본 3회) 시 무한 루프 차단.
  - `Stop`: `.agents/goal-ledger.json` 미완료 슬라이스, Git 충돌 마커, `verifyCommand` 실행 결과를 검증하며, `ownerSessionId` 격리로 서브에이전트가 갇히지 않습니다.
- **직교형 스킬 3종**: `goal-harness`, `tdd-slice`, `compound-memory`.
- **스마트 기본값(`balanced`) & 1줄 정책 선택**:

| 정책 키 | `balanced` (기본) | `strict` | `permissive` |
| :--- | :---: | :---: | :---: |
| `destructiveInteractive` | `force_ask` / `ask` | `deny` | `force_ask` / `ask` |
| `destructiveInGoal` | `deny` | `deny` | `force_ask` / `ask` |
| `outsideWriteInteractive` | `allow` | `force_ask` / `ask` | `allow` |
| `outsideWriteInGoal` | `force_ask` / `ask` | `deny` | `allow` |
| `antiTestSkip` | `deny` | `deny` | `off` |
| `stopVerify` | `true` | `true` | `true` |
| `maxIdenticalFailures` | `3` | `2` | `5` |

```bash
python plugins/solo-goal-harness/scripts/goal_guard.py config --show
python plugins/solo-goal-harness/scripts/goal_guard.py config --preset strict
```

---

## MCP Tools (총 9종 — Zero Tool Bloat)

### 지식 & 기술 레이더 (`knowledge_docs` — 5종)
| Tool 이름 | 입력 파라미터 | 설명 |
| :--- | :--- | :--- |
| `search_tech_radar` | `query`, `kind?`, `limit=5` (최대 10) | FTS5 + `sqlite-vec` 하이브리드 RRF 검색 후 240자 요약, `estTokens`, `headings` 목차 반환 |
| `get_item` | `id`, `section?` | 본문(최대 32,000자) 또는 지정 `##`/`###` 섹션 발췌 + `headings`, 태그, URL, `[[wikilink]]` 기반 `linkedIds` 반환 |
| `get_recent` | `kind?`, `since_days=7`, `limit=10` | 최근 수집·저장된 항목 요약 목록을 최신순 반환(`estTokens`, `headings` 포함) |
| `get_architecture_note` | `topic`, `limit=5` | `kind='note'` 범위 개인 ADR/트러블슈팅 노트 하이브리드 검색 |
| `add_note` | `title`, `body_md`, `tags?` | 긴 마크다운 ADR/노트를 결정적 슬러그 ID로 저장하고 벡터 색인 갱신 |

### 멀티 에이전트 공유 메모리 (`agent_memories` — 4종)
| Tool 이름 | 입력 파라미터 | 설명 |
| :--- | :--- | :--- |
| `remember` | `fact`, `category`, `project?`, `supersede_id?`, `ttl_days?`, `slot?`, `related_files?` | 핵심 기억(최대 500자) 저장 + 벡터 중복 병합/충돌 힌트 + 원자적 `slot` 덮어쓰기 + `related_files` 신선도 추적 |
| `recall` | `query`, `project?`, `category?`, `limit=5` | FTS5 + `sqlite-vec` 하이브리드 RRF 기억 검색(`project` + `global`) 및 `isStale` 신선도 플래그 반환 |
| `get_project_context` | `project`, `limit_per_section=5` | 원샷 세션 브리핑(`activeCheckpoints` + 전역 선호 + 활성 인계/TODO + 결정/함정) |
| `forget` | `id` | 완료·폐기된 기억/체크포인트를 테이블과 `vec0`에서 즉시 삭제 |

---

## 로컬 ONNX 임베딩 모델 비교 및 추천

기본 내장 어댑터(`LocalOnnxEmbeddingProvider`)는 빠른 CPU 기동과 저메모리를 위해 **`multilingual-e5-small`**을 사용합니다. 필요 시 `IEmbeddingProvider`를 교체하고 `KnowledgeMcp embed --reindex`로 전환할 수 있습니다.

| 모델 | 세대 / 크기 (양자화 기준) | 한국어·코드 검색 품질 | 로컬 CPU 부담 | 추천 시나리오 |
| :--- | :--- | :---: | :---: | :--- |
| **`multilingual-e5-small`** *(기본 내장)* | 2024 / 118M (~123 MB, 384차원) | 중상 (FTS5 보조용 최적) | **매우 낮음** (100건 ~12초) | 일반 노트북 CPU · 100~5,000건 개인 지식 DB |
| **`EmbeddingGemma-300M`** *(Google)* | 2025~2026 / ~300M (~200~300 MB) | **상** (다국어·코드 균형) | 낮음~중간 | Matryoshka(768->384/256차원) 지원 · 경량 업그레이드 1순위 |
| **`Qwen3-Embedding-0.6B`** | 2025~2026 / ~600M (~500 MB+, RAM ~1.2 GB) | **최상** (한국어 RAG 1티어) | 중간 (Apple Silicon 쾌적) | 32K 긴 컨텍스트 · 대규모 한국어 문서 시맨틱 검색 |
| **`BGE-M3`** | 2024 / 568M (~1.1 GB) | 상 | 높음 | Dense+Sparse+ColBERT 복합 파이프라인 필요 시 |

---

## CLI 명령어 및 소스 빌드

```bash
KnowledgeMcp setup [--skip-model] [--force-model] [--no-plugin] [--dry-run] [--clients=...]
KnowledgeMcp doctor [--db <path>]
KnowledgeMcp serve [--db <path>]
KnowledgeMcp collect [--db <path>]
KnowledgeMcp import-notes <dir> [--db <path>]
KnowledgeMcp export-notes <out-dir> [--db <path>] [--notes-only]
KnowledgeMcp embed [--db <path>] [--reindex]

# 전체 테스트 실행 (.NET 43개 + Python 플러그인 14개 = 57개)
dotnet test KnowledgeMcp.sln
python -m unittest discover -s plugins/solo-goal-harness/scripts -p "test_*.py" -v
```

### 지원 사전 빌드 플랫폼
- **Windows x64** (`win-x64`, `vec0.dll`)
- **macOS Apple Silicon** (`osx-arm64`, `vec0.dylib`, ad-hoc 서명 포함)
- **Linux x64** (`linux-x64`, `vec0.so`)
- **Linux ARM64** (`linux-arm64`, `vec0.so`)

---

## 변경 이력 (Changelog)

### `v2.0.0` — 30초 1줄 설치, 기억 신선도 감지 & 범용 멀티 에이전트 하네스
- **1줄 설치·자가 진단(`setup` / `doctor`)**: ONNX 모델 SHA-256 검증 다운로드, Antigravity·Claude Code·Codex CLI·Gemini CLI 설정 멱등 병합(`.bak` 백업), `scripts/install.sh` 및 `scripts/install.ps1` 추가.
- **토큰 예산 텔레메트리 & `[[wikilink]]` 그래프**: 검색/목록 요약(`KnowledgeSummary`)에 `estTokens`·`headings` 미리보기 추가, `get_item`에 코드 블록 제외 `[[wikilink]]` 파싱 `linkedIds` 추가 (**MCP 툴 9개 유지**).
- **코드 연동 신선도 감지**: `agent_memories`에 무중단 `related_files` 컬럼 마이그레이션 및 `recall`·`get_project_context`의 자동 `isStale` 플래그 추가.
- **양방향 마크다운 내보내기**: `KnowledgeMcp export-notes <out-dir> [--notes-only]` 추가(YAML frontmatter 노트 + 프로젝트별 메모리 마크다운).
- **범용 `solo-goal-harness v2.0.0`**: Antigravity + Claude Code 듀얼 훅 프로토콜 자동 지원, 컴팩션 복구용 `SessionStart` 훅, `ownerSessionId` 서브에이전트 트랩 방지, `tdd-slice`·`compound-memory` 스킬 번들, Claude Code 마켓플레이스(`.claude-plugin/marketplace.json`)·Gemini CLI·Codex CLI 매니페스트 추가.
- **크로스 OS CI, Linux ARM64 & 한/영 문서**: `ubuntu-latest`/`macos-15`/`windows-latest` CI 워크플로, `linux-arm64` 릴리스 빌드, 영문 기본 `README.md` + 한국어 `README.ko.md` 구축 (자동화 테스트 57/57 통과).

### `v1.2.0` — 자율 `/goal` 체크포인트 슬롯 & Solo Goal Harness 플러그인
- `remember`의 `checkpoint` 카테고리(7일 TTL) 및 원자적 `slot` 덮어쓰기, `get_project_context` 최상단 `activeCheckpoints`, 임베딩 전 Poka-Yoke 검증, `plugins/solo-goal-harness` 번들 추가.

### `v1.1.0` — OpenMemory-Lite 멀티 에이전트 공유 메모리 통합
- 물리 분리된 SQLite FTS5/`vec0` 테이블 기반 `remember`, `recall`, `get_project_context`, `forget` 4종 추가, 로컬 ONNX 중복 병합/충돌 힌트, 14일 TTL 자동 만료 정리.

### `v1.0.0` — 초기 릴리스
- `.NET 11` 단일 바이너리 STDIO MCP 서버(지식·기술 레이더 5종), FTS5 + `sqlite-vec` + 로컬 ONNX RRF 하이브리드 검색, 수집기 3종, 마크다운 노트 임포터.

---

## 라이선스

[MIT](LICENSE)
