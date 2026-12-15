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

# 호스트 RAM/디스크 기준으로 FTS5-only vs multilingual-e5-small 자동 선택
~/.knowledge-mcp/KnowledgeMcp setup --profile=auto

# 언제든 DB, 하드웨어 SIMD/RAM, 임베딩 적합도 표, 콜드/웜 ONNX 지연, 스킬 위생 점검 (--json 지원)
~/.knowledge-mcp/KnowledgeMcp doctor --json
```
</details>

---

## 왜 KnowledgeMcp인가? (오픈소스 비교)

인기 오픈소스 에이전트 메모리 MCP·자율 하네스의 핵심 장점은 조합하고, 무거운 인프라·토큰 낭비·단일 에이전트 종속 단점은 제거했습니다:

| 핵심 역량 | **KnowledgeMcp `v2.2`** | `claude-mem` | `OpenMemory` / `Mem0` | `Basic Memory` | 기본 `/goal` / Ralph 루프 |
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

    subgraph Engine["KnowledgeMcp v2.2 (단일 바이너리)"]
        MCP["MCP 툴 9종 + 프롬프트 3종\n+ 리소스 템플릿 2종"]
        SEC["ContentSecurityGuard\n(시크릿 + BiDi + 인젝션 방어)"]
        CACHE["프로세스 간 무효화 ReadCache\n(SQLite write_gen 기반)"]
        RRF["하이브리드 검색\nFTS5 Trigram + sqlite-vec RRF (k=60)"]
        ONNX["로컬 ONNX Runtime\n하드웨어 자동 스레드 튜닝 (₩0)"]
        CLI["CLI: setup --profile · doctor --json\ncollect · import/export-notes · embed"]
    end

    subgraph Storage["~/.knowledge-mcp/knowledge.sqlite (WAL, 스키마 v1)"]
        DOCS["knowledge_docs\n(고정 rid, 후행 body_md)\nADR, 노트, 기술 레이더"]
        MEM["agent_memories\n(Bitemporal valid_to + 감쇠)\n결정, 함정, 체크포인트"]
        MD["마크다운 볼트\nnotes/*.md <-> [[wikilinks]]"]
    end

    Clients <--> MCP
    MCP --> CACHE
    CACHE --> RRF
    RRF --> ONNX
    RRF --> DOCS
    RRF --> MEM
    CLI <--> DOCS
    CLI <--> MEM
    CLI <--> MD
```

**물리적 테이블 분리 (노이즈 오염 0%):** 정제된 지식·ADR(`knowledge_docs`)과 작업 기억(`agent_memories`)이 별도의 FTS5/`vec0` 테이블을 사용하므로 일시적 작업 기억이 기술 문서 검색 품질을 떨어뜨리지 않습니다.

---

## 핵심 기능 (`v2.2.0`)

- **공유 메모리 보안 가드 (`ContentSecurityGuard`) & 개인 노트 우선 보호**
  - `remember` 쓰기 시 8종 시크릿 패턴(실제 시크릿 값 비노출), 보이지 않는 BiDi/Zero-width 스푸핑 문자, 프롬프트 인젝션 페이로드를 즉시 차단합니다. `add_note`에는 보안 ADR 오탐을 피하기 위해 시크릿·BiDi만 문맥 범위로 검증합니다.
  - 기존/외부 변조 DB 행이 조회될 때는 `[BLOCKED: ... — forget('<id>')]`로 읽기 시점 무력화하여 4개 에이전트 간 오염 전파를 차단합니다.
  - 비필터 하이브리드 검색에서 개인 `note`(ADR)에 미세 타이브레이커 가산(`+0.0005`)을 적용해 대량 `hn`/`trend` 수집물에 밀리지 않게 보호합니다.
- **제로 의존성 하드웨어 진단, 임베딩 적합도 매트릭스 & ONNX 자동 튜닝 (`doctor --json`, `setup --profile=auto`)**
  - 순수 `.NET 11`로 CPU 코어·SIMD(`AVX-512`/`AVX-VNNI`/`AVX2`/`NEON`/`ARM64-DP`)·OS RAM(`GlobalMemoryStatusEx`/`/proc/meminfo`/cgroup/`GC`)·디스크 여유를 감지해 `IntraOpNumThreads`, `InterOpNumThreads = 1`, `BatchMaxParallelism`을 자동 튜닝합니다(`KNOWLEDGE_MCP_ONNX_THREADS` 오버라이드 지원).
  - `doctor [--json]`이 ONNX **콜드 로드**와 **웜 중앙값 `✓`** 지연을 분리 실측하고, 보수적 사이드카 RAM 예산(`min(가용 40%, 전체 25%)`) 기준 5개 프로필 적합도 매트릭스와 **스킬 위생 점검(`SkillHygieneScanner`)** 결과를 출력합니다.
  - `setup --profile=auto`는 디스크·RAM을 사전 확인해 저사양 호스트에서 자동으로 `FTS5-only` 모드로 안전 전환합니다.
- **콜드스타트 안전화, 컨텍스트 예산 & MCP 프롬프트 3종 (툴 9개 유지)**
  - `KnowledgeDb`가 메인 DB 없는 고아 `-wal`/`-shm` 잔존 시 조용한 유실 대신 명시적 오류를 발생시키고, 멀티 에이전트 동시 콜드스타트 시 `SQLITE_BUSY`/`SQLITE_LOCKED`를 지수 백오프로 자동 재시도합니다.
  - `get_project_context(..., max_chars=8000)`가 체크포인트 최우선 순서로 응답 길이를 제어하며 `ReadCache` 엔트리를 공유합니다.
  - MCP 프롬프트 3종(**`session_bootstrap`**, **`capture_decision`**, **`lean_review`**)과 리소스 템플릿 2종을 노출하면서 **MCP 툴 9개(Zero Tool Bloat)** 를 그대로 유지합니다.
- **3단계 점진적 조회, `detail="compact"`, Bitemporal 이력 & `ReadCache`**
  - 검색/목록 `detail="compact"`, `get_item(section?, max_chars?)` + `[[wikilinks]]` `linkedIds`, `validTo`/`supersededBy` 이중시간 이력(`recall(..., include_history=true)`), 카테고리별 시간 감쇠, 실시간 `isStale`, 프로세스 간 `write_gen` 무효화 `ReadCache`를 기본 제공합니다.

---

## 실측 성능 벤치마크 (`v2.1.0` vs `v2.0.0`)

`bench/KnowledgeMcp.Bench` 동일 조건(`--docs 1000 --memories 500 --iterations 200 --repeat 3`, 실 `multilingual-e5-small` ONNX + `sqlite-vec`, Windows x64 CPU) 3회 반복 중앙값 기준:

| 워크로드 (p50 지연시간) | `v2.0.0` 기준선 | `v2.1.0` (비캐시) | `v2.1.0` (`ReadCache`) | 기준선 대비 배수 |
| :--- | :---: | :---: | :---: | :---: |
| 반복 하이브리드 검색 (`search_tech_radar`) | `12.042 ms` | `2.727 ms` (`4.4배`) | **`0.030 ms`** | **401배** |
| 공유 메모리 검색 (`recall`) | `6.142 ms` | `1.238 ms` (`5.0배`) | **`0.022 ms`** | **279배** |
| 최신 항목 목록 (`get_recent`) | `2.338 ms` | **`0.054 ms`** (`43.3배`) | **`0.024 ms`** | **97배** |
| 세션 브리핑 (`get_project_context`) | `0.440 ms` | `0.223 ms` (`2.0배`) | **`0.026 ms`** | **17배** |
| 2글자 단문 검색 (`LIKE`) | `9.092 ms` | **`2.083 ms`** | — | **4.4배** |
| 웜 하이브리드 검색 (서로 다른 50개 쿼리) | `25.008 ms` | **`10.930 ms`** | — | **2.3배** |
| 대량 ONNX 인덱싱 (`200 docs`) | `14.71 docs/s` | **`16.45 docs/s`** | — | **1.12배** |

> 100배 이상 가속은 프로세스 간 `write_gen`으로 정합성이 보장되는 `ReadCache` 반복 조회 구간 수치이며, 비캐시 경로에서도 `body_md` 후행 배치·`published_at` 인덱스·쿼리 임베딩 LRU 캐시·병렬 하이브리드 실행으로 2배~43배 개선되었습니다.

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

- **4-에이전트 네이티브 결정론적 훅 (`scripts/goal_guard.py` v2.2.0)**
  - **Antigravity**, **Claude Code**, **Gemini CLI**(`SessionStart`/`PreCompress`/`BeforeAgent`/`BeforeTool`/`AfterTool`/`AfterAgent` in `hooks/gemini-hooks.json`), **Codex CLI**(`hooks/codex-hooks.json`, `${PLUGIN_ROOT}`) 네이티브 어댑터 통합 지원.
  - `SessionStart` + Gemini `PreCompress`→`BeforeAgent`: 활성 목표가 있을 때 시각 없는 결정론적 `<= 2,048 B` 인라인 `<solo_goal_state>` 블록(진행률, 남은 슬라이스, 직전 `--evidence`, `dirtySinceLastVerify`, 미해결 `openErrors`)을 주입해 KV 캐시를 보존하면서 압축 후 맥락을 즉시 복원합니다(평소 완전 무음).
  - `PreToolUse` / `BeforeTool`: 파괴적 명령 방화벽, **정적 시크릿 스캔 게이트**(8종, 실제 값 비노출), 워크스페이스 외부 쓰기 제어, **테스트 스킵 + 셸 테스트 우회 플래그 차단**(`--no-verify`, `git commit -n`, `--skip-tests`, `-DskipTests`, `gradle -x test`).
  - `PostToolUse` + `PreInvocation`: 동일 실패 명령 반복(기본 3회) 차단, 동일 명령 성공 시 `openErrors` 구조적 자동 해소 및 `dirtySinceLastVerify` 리셋.
  - `Stop` / `AfterAgent`: `.agents/goal-ledger.json`, Git 충돌 마커, `verifyCommand`를 `ownerSessionId` 격리로 검증하며, 재시도 한도 소진 시 `status: "incomplete"`와 `unverifiedReason`을 명시 기록합니다.
- **직교형 스킬 3종**: `goal-harness`, `tdd-slice`(최소 변경 사다리 + Never-Cut 안전 불변식 + `[PROVEN]`/`[HYPOTHESIS]` 증거 기반 핸드오프), `compound-memory`(증거 확인 메모리 + `shortcut:` 부채 추적).
- **스마트 기본값(`balanced`) & 1줄 정책 선택**:

| 정책 키 | `balanced` (기본) | `strict` | `permissive` |
| :--- | :---: | :---: | :---: |
| `destructiveInteractive` | `force_ask` / `ask` | `deny` | `force_ask` / `ask` |
| `destructiveInGoal` | `deny` | `deny` | `force_ask` / `ask` |
| `secretScanInteractive` | `force_ask` / `ask` | `deny` | `off` |
| `secretScanInGoal` | `deny` | `deny` | `force_ask` / `ask` |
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
| `search_tech_radar` | `query`, `kind?`, `limit=5` (최대 10), `detail="standard"\|"compact"` | FTS5 + `sqlite-vec` 하이브리드 RRF 검색 후 요약(240자 / `compact` 120자), `estTokens`, `headings` 목차 반환 |
| `get_item` | `id`, `section?`, `max_chars=32000` | 본문(`[500, 32000]`자 캡) 또는 지정 `##`/`###` 섹션 발췌 + `headings`, 태그, URL, `[[wikilink]]` 기반 `linkedIds` 반환 |
| `get_recent` | `kind?`, `since_days=7`, `limit=10`, `detail="standard"\|"compact"` | 최근 수집·저장된 항목 요약 목록을 최신순 반환(`estTokens`, `headings` 포함) |
| `get_architecture_note` | `topic`, `limit=5`, `detail="standard"\|"compact"` | `kind='note'` 범위 개인 ADR/트러블슈팅 노트 하이브리드 검색 |
| `add_note` | `title`, `body_md`, `tags?` | 긴 마크다운 ADR/노트를 결정적 슬러그 ID로 저장하고 벡터 색인 갱신 |

### 멀티 에이전트 공유 메모리 (`agent_memories` — 4종)
| Tool 이름 | 입력 파라미터 | 설명 |
| :--- | :--- | :--- |
| `remember` | `fact`, `category`, `project?`, `supersede_id?`, `ttl_days?`, `slot?`, `related_files?` | 핵심 기억(최대 500자) 저장 + 벡터 중복 병합/충돌 힌트 + `supersede_id`/비체크포인트 `slot` Bitemporal 이력 보관 + `related_files` 신선도 추적 |
| `recall` | `query`, `project?`, `category?`, `limit=5`, `include_history=false` | FTS5 + `sqlite-vec` 하이브리드 RRF 기억 검색(카테고리별 시간 감쇠 + `isStale` 플래그 + `include_history=true` 시 보관 이력 포함) |
| `get_project_context` | `project`, `limit_per_section=5`, `max_chars=8000` | `[1000, 32000]`자 예산 내 원샷 세션 브리핑(`activeCheckpoints` 최우선, 인계/TODO, 결정/함정, 전역 선호) |
| `forget` | `id` | 완료·폐기된 기억/체크포인트를 테이블과 `vec0`에서 즉시 영구 삭제 |

### MCP 프롬프트 & 리소스 템플릿 (툴 추가 0개)
- **프롬프트**: `session_bootstrap(project)` · `capture_decision(project, summary, related_files?)` · `lean_review(project, scope?)`
- **리소스 템플릿**: `knowledge://item/{id}` (`text/markdown`) · `knowledge://context/{project}` (`application/json`)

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
KnowledgeMcp setup [--profile auto|fts5|e5-small] [--skip-model] [--force-model] [--no-plugin] [--dry-run] [--clients=...] [--ram-mb <MB>]
KnowledgeMcp doctor [--db <path>] [--json] [--ram-mb <MB>]
KnowledgeMcp serve [--db <path>]
KnowledgeMcp collect [--db <path>]
KnowledgeMcp import-notes <dir> [--db <path>]
KnowledgeMcp export-notes <out-dir> [--db <path>] [--notes-only]
KnowledgeMcp embed [--db <path>] [--reindex]

# 전체 테스트 실행 (.NET 67개 + Python 플러그인 21개 = 88개)
dotnet test KnowledgeMcp.sln
python -m unittest discover -s plugins/solo-goal-harness/scripts -p "test_*.py" -v

# 로컬 성능 벤치마크 실행 (임시 합성 DB 사용)
dotnet run -c Release --project bench/KnowledgeMcp.Bench -- --docs 1000 --memories 500 --iterations 200 --repeat 3
```

### 지원 사전 빌드 플랫폼
- **Windows x64** (`win-x64`, `vec0.dll`)
- **macOS Apple Silicon** (`osx-arm64`, `vec0.dylib`, ad-hoc 서명 포함)
- **Linux x64** (`linux-x64`, `vec0.so`)
- **Linux ARM64** (`linux-arm64`, `vec0.so`)

---

## 변경 이력 (Changelog)

### `v2.2.0` — 공유 메모리 보안 가드, 하드웨어 적합도 매트릭스 (`doctor --json`), 콜드스타트 안전화 & 증거 기반 하네스
- **공유 메모리·노트 보안 가드 (`ContentSecurityGuard`)**: `remember` 쓰기 시 8종 시크릿(값 비노출)·BiDi/Zero-width 스푸핑·프롬프트 인젝션 차단, `add_note` 문맥 범위 시크릿/BiDi 검증, 변조된 기존 DB 행 읽기 시점 `[BLOCKED: ... — forget('<id>')]` 무력화, 비필터 하이브리드 검색 개인 노트 가산(`+0.0005`) 추가.
- **제로 의존성 하드웨어 프로브, 임베딩 적합도 표 & ONNX 자동 튜닝**: 순수 `.NET 11` `HardwareProbe`(CPU 코어·SIMD·크로스 OS RAM/cgroup·디스크), ONNX 스레드/병렬도 자동 튜닝(`KNOWLEDGE_MCP_ONNX_THREADS` 오버라이드), `doctor [--json] [--ram-mb]` 콜드/웜 `✓` 분리 측정 + 5개 프로필 사이드카 적합도 매트릭스 + `SkillHygieneScanner`, `setup --profile=auto` 저RAM/디스크 가드레일 추가.
- **SQLite 콜드스타트 가드, 컨텍스트 예산 & `lean_review` 프롬프트**: `KnowledgeDb` 고아 `-wal`/`-shm` 감지 및 동시 콜드스타트 `SQLITE_BUSY` 재시도, `ReadCache` 공유형 `get_project_context(..., max_chars=8000)`, 증거 우선 `capture_decision`, 3번째 MCP 프롬프트 `lean_review` 추가 (**MCP 툴 9개 유지**).
- **`solo-goal-harness v2.2.0`**: 셸 테스트 우회 플래그 차단(`--no-verify`, `git commit -n`, `--skip-tests`, `-DskipTests`, `gradle -x test`), `Stop` 한도 소진 시 `status: "incomplete"` 명시, 시각 없는 `<= 2,048 B` 인라인 `<solo_goal_state>` 복구 블록 + `openErrors` 구조적 해소 + `dirtySinceLastVerify` + `pass-slice --evidence` + `hook-errors.log`, Gemini CLI `PreCompress`→`BeforeAgent` 2단계 복구, `tdd-slice`/`compound-memory`/`goal-harness`/`AGENTS.md`/`GEMINI.md` 최소 변경·증거 기반 규율 반영 (자동화 테스트 **88/88** 통과: `.NET` 67 + `Python` 21).

### `v2.1.0` — 스키마 v1 성능 혁신, 프로세스 간 캐시, Bitemporal 이력, MCP 프롬프트/리소스 & 4-에이전트 시크릿 스캔
- **스키마 v1 마이그레이션 & 스토리지 가속 (`PRAGMA user_version = 1`)**: 마이그레이션 전 온라인 SQLite 백업(`<db>.pre-schema-v1.bak`) 자동 생성, `VACUUM` 안전 `rid INTEGER PRIMARY KEY`, `body_md` 마지막 컬럼 배치(overflow 페이지 탐색 제거), `idx_knowledge_docs_published` 인덱스, PRAGMA 튜닝(`cache_size`/`mmap_size`/`temp_store`), `kv_meta(write_gen)` 트리거 추가. 비캐시 `get_recent` **43.3배**(`2.34 ms -> 0.054 ms`), `recall` **5.0배** 단축.
- **프로세스 간 무효화 `ReadCache` & ONNX 최적화**: `write_gen` 기반 `ReadCache` + 실시간 `isStale` 재계산으로 반복 조회 `search_tech_radar` **0.030 ms(401배)**, `recall` **0.022 ms(279배)**, `get_recent` **0.024 ms(97배)** 달성. 쿼리 임베딩 LRU 캐시(256건), `serve` 백그라운드 ONNX 웜업, `Span<float>` 풀링, 병렬 비패딩 임베딩(`cosine=1.0`), 60초 쓰로틀링 만료 정리, 병렬 하이브리드 검색 적용.
- **Bitemporal 메모리 이력, 카테고리별 시간 감쇠 & `null` 생략**: `supersede_id` 및 비체크포인트 `slot` 덮어쓰기 시 기존 기억 보관(`validTo`, `supersededBy`) 및 `recall(..., include_history=true)` 지원, 카테고리별 최신성 감쇠 가중치(`handoff`/`todo`/`checkpoint` 7일, `gotcha` 90일, `decision` 180일, `preference` 감쇠 없음), `WhenWritingNull` JSON 직렬화 적용.
- **`detail="compact"`, `max_chars`, MCP 프롬프트/리소스**: 검색/목록 3종 `detail="compact"`, `get_item` `max_chars`(`[500, 32000]`), MCP 프롬프트 2종(`session_bootstrap`, `capture_decision`), 리소스 템플릿 2종(`knowledge://item/{id}`, `knowledge://context/{project}`) 추가 (**MCP 툴 9개 유지**).
- **`solo-goal-harness v2.1.0` & 리팩터링**: 8종 정적 시크릿 스캔 게이트(`secretScanInteractive`/`secretScanInGoal`, 시크릿 원문 비노출), 1차 소스 검증 기반 Gemini CLI(`hooks/gemini-hooks.json`)·Codex CLI(`hooks/codex-hooks.json`) 네이티브 훅 어댑터, `RankFusion`/`AppInfo.Version`/클라이언트 타겟 테이블 통합 (자동화 테스트 **72/72** 통과).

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
