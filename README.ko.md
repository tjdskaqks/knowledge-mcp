# KnowledgeMcp

[English](README.md) | **한국어**

[![Latest Release](https://img.shields.io/github/v/release/tjdskaqks/knowledge-mcp?display_name=tag&color=512BD4)](https://github.com/tjdskaqks/knowledge-mcp/releases/latest)
[![CI](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![MCP Tools](https://img.shields.io/badge/MCP%20Tools-9%20(Zero%20Bloat)-10B981)](#mcp-tools-9종--프롬프트-3종--리소스-3종)
[![Zero Telemetry](https://img.shields.io/badge/Telemetry-0%20(CI%20Enforced)-0EA5E9)](SECURITY.md)

### Claude Code · Codex CLI · Gemini CLI · Antigravity가 하나의 로컬 기억을 `₩0`에 공유합니다 — CI로 검증된 제로 텔레메트리.

세션이 압축되거나 코딩 에이전트를 바꿀 때마다 아키텍처와 과거 버그 원인을 다시 설명하지 마세요. `KnowledgeMcp`는 하이브리드 검색(**SQLite WAL + Dual-FTS5(`unicode61`+`trigram`) + 인메모리 SIMD `TensorPrimitives.Dot` + `sqlite-vec` + Zero-Copy 로컬 CPU ONNX**), **3단계 점진적 조회**, **`<private>` 임베딩 전 자동 마스킹**, 그리고 **4-에이전트 자율 `/goal` 안전 하네스**를 단일 `.NET 11` 바이너리에 담았습니다 — Docker·백그라운드 LLM 과금 없이 프로세스 간 캐시 조회 **`0.003 ms` (`3 µs`, 기준선 대비 4,014배)**로 동작합니다.

**[30초 1줄 설치](#30초-1줄-설치)** · **[최신 릴리즈 다운로드](https://github.com/tjdskaqks/knowledge-mcp/releases/latest)** · **[왜 KnowledgeMcp인가](#왜-knowledge-mcp인가)** · **[보안 아키텍처](SECURITY.md)** · **[실측 벤치마크](#실측-성능-벤치마크)** · **[자율 `/goal` 하네스](#번들-4-에이전트-자율-goal-하네스-pluginssolo-goal-harness)**

---

## 30초 1줄 설치

명령어 1줄로 OS별 단일 바이너리 설치, 다국어 ONNX 모델(~123 MB) SHA-256 무결성 검증 다운로드, 기존 클라이언트 설정 `.bak` 백업 후 자동 병합, `doctor` 하드웨어 자가 진단까지 완료합니다:

### macOS (Apple Silicon) & Linux (`x64` / `arm64`)
```bash
curl -fsSL https://raw.githubusercontent.com/tjdskaqks/knowledge-mcp/master/scripts/install.sh | bash
```

### Windows (PowerShell)
```powershell
irm https://raw.githubusercontent.com/tjdskaqks/knowledge-mcp/master/scripts/install.ps1 | iex
```

> **제로 리스크 보장:** 100% 로컬 SQLite 파일(`~/.knowledge-mcp/knowledge.sqlite`), SHA-256 검증 모델 다운로드, 기존 설정 수정 전 자동 `.bak` 백업, `export-notes`로 언제든 마크다운 추출 가능, 그리고 `serve` 실행 중 외부 네트워크 호출 0건을 CI에서 매 커밋 검증합니다.

<details>
<summary>선택 설치 및 진단 플래그 (드라이런 · 저사양 자동 프로필 · JSON 진단)</summary>

```bash
# 실제 파일 수정 없이 변경 예정 클라이언트 설정만 미리보기
~/.knowledge-mcp/KnowledgeMcp setup --dry-run

# 호스트 RAM/디스크 기준으로 FTS5-only(~25 MB RAM) vs multilingual-e5-small 자동 선택
~/.knowledge-mcp/KnowledgeMcp setup --profile=auto

# 123 MB ONNX 모델 생략 (초경량 FTS5 전용 모드)
~/.knowledge-mcp/KnowledgeMcp setup --skip-model

# 특정 클라이언트만 선택 등록 (antigravity, claude, codex, gemini)
~/.knowledge-mcp/KnowledgeMcp setup --clients=claude,codex

# DB, CPU SIMD/RAM, 임베딩 적합도 매트릭스, 콜드/웜 ONNX 지연, WAL·고아 벡터, 스킬 위생 점검 및 자동 복구
~/.knowledge-mcp/KnowledgeMcp doctor
~/.knowledge-mcp/KnowledgeMcp doctor --json
~/.knowledge-mcp/KnowledgeMcp doctor --fix --vacuum

# SHA-256 증분 마크다운 볼트 임포트 (미변경 파일 임베딩 생략, --prune / --force 지원)
~/.knowledge-mcp/KnowledgeMcp import-notes ./docs --prune
```
</details>

---

## 실전에서 체감하는 4가지 핵심 이점

- **1. 3단계 점진적 조회 & 단일 왕복 배치 조회 (`Index` → `Timeline` → `Batch/Query 발췌`)**
  - **1단계(경량 목록 + 멀티 쿼리):** `search_tech_radar`·`recall`이 `queries[]`(최대 5개 단일 왕복 RRF 융합), `detail="compact"`, `estTokens`, `headings` 목차를 반환합니다.
  - **2단계(1-hop 시간축 타임라인 + 필터):** `recall(around_id="mem:..." | "auto")`로 단일 왕복 타임라인을 조회하며, `file`, `date_start`, `date_end` 필터와 `isStale` 랭킹 감점을 지원합니다.
  - **3단계(배치/핀포인트 발췌 + 백링크):** `get_item`이 단일 `id` 외에 **배치 `ids`(최대 10개, `max_chars` 공정 분배)**, `section`, `from_line`/`line_count`, **`query` 스마트 발췌**(토큰 80% 이상 절감), 나가는 `linkedIds`, O(1) 역방향 **`backlinks`**를 반환하며, 정적 리소스 **`knowledge://stats`**로 캐시 적중률과 추정 토큰 절감량을 확인합니다(툴 9개 고정).
- **2. 마이크로초(`3 µs`) 크로스 프로세스 캐시 + Dual-FTS5 + 인메모리 SIMD 벡터 검색**
  - 경량 `PRAGMA data_version` 탐지 + 물리 연결당 1회 초기화 + `ValueTask` `ReadCache`로 반복 검색 **`0.003 ms` (`4,014배`)**, 반복 회상 **`0.004 ms` (`1,536배`)**, 연결 오픈 **`0.1 µs` (`215배`)**, 비캐시 하이브리드 검색 **`2.325 ms` (`10.8배`)**를 달성했습니다. Dual-FTS5(`unicode61 tokenchars '#+'` + `trigram` + Relaxed OR 폴백), `TensorPrimitives.Dot` 인메모리 SIMD 검색, 사이드카 `knowledge.qcache.sqlite`(프로세스 재시작 시 ONNX 로드 우회)를 결합합니다.
  - 순수 `.NET 11` `HardwareProbe`가 CPU 코어·SIMD(`AVX-VNNI`/`AVX2`/`NEON`)·OS RAM(Linux cgroup v2 포함)·디스크 여유를 감지해 Zero-Copy `OrtValue` ONNX 스레드를 자동 튜닝(`✓ 4.1 ms` 웜 중앙값)하고 `doctor`에 **임베딩 적합도 표**를 출력합니다.
- **3. 보안 최우선 설계 & CI 강제 제로 텔레메트리 ([`SECURITY.md`](SECURITY.md))**
  - **CI 정적 제로 텔레메트리 감사:** `SecurityEnforcementTests.cs`가 Linux·macOS·Windows CI에서 매 커밋마다 `src/KnowledgeMcp/`와 `goal_guard.py` 소스를 전수 검사해 `serve` 중 외부 네트워크 호출이 없음을 증명합니다.
  - **`<private>` 임베딩 전 마스킹 & 임시 태그 자동 제거:** `<private>...</private>`(미닫힘 시 Fail-Closed)을 ONNX 임베딩·SQLite·내보내기 **이전**에 `[REDACTED]`로 치환하며, `<solo_goal_state>`·`<claude-mem-context>`·`<persisted-output>`·`<system-reminder>` 태그도 자동 제거합니다.
  - **12종 시크릿 + BiDi·프롬프트 인젝션 방어:** AWS·GitHub·Anthropic·OpenAI·Google·Slack·PEM·Stripe·HuggingFace·npm·비밀번호 포함 DB URI 12종(실제 값 비노출), BiDi 스푸핑, 프롬프트 인젝션을 쓰기 시 차단하고, 기존 변조 행은 읽기 시 `[BLOCKED: ... — forget('<id>')]`로 무력화하며, Linux/macOS에서 DB 파일 권한을 `0600`으로 잠급니다.
- **4. 증거 기반 4-에이전트 자율 `/goal` 하네스**
  - 번들 `plugins/solo-goal-harness`가 **Antigravity · Claude Code · Gemini CLI**(`PreCompress`→`BeforeAgent` 포함) · **Codex CLI**에서 동작합니다. 파괴적 명령, 12종 시크릿 유출, 셸 테스트 우회(`--no-verify`, `git commit -n`, `-DskipTests`, `gradle -x test`), 악성 `verifyCommand`를 차단(타임아웃 시 자식 프로세스 트리 완전 종료)하며, 0-LLM 읽기 전용 `PreToolUse(Read)` 파일 주의사항 힌트(`<= 300 B`, 세션당 1회, fail-open)와 `resume` 중복 주입 방지를 포함합니다.

---

## 왜 KnowledgeMcp인가?

`claude-mem`, `context-mode`, `OpenMemory`, `Basic Memory`, `llmfit`, `ponytail`, `hermes-agent`의 검증된 강점만 MIT 단일 바이너리로 통합하고, 추가 LLM 과금과 무거운 런타임 의존성은 제거했습니다:

| 핵심 역량 | **KnowledgeMcp** | `claude-mem` | `context-mode` | `OpenMemory` / `Mem0` | `Basic Memory` |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **런타임 무게** | **단일 바이너리(`.NET 11`) + SQLite 1개** | Node + SQLite + Chroma | Node 24 + SQLite + Git Bash | Python + Docker + 벡터 DB | Python + SQLite + MD |
| **메모리 추출 추가 LLM 비용** | **`₩0` (백그라운드 LLM 호출 0회)** | 백그라운드 LLM 호출 | `₩0` | 매 턴 LLM 추출 비용 | `₩0` |
| **멀티 에이전트 동시 공유** | **Claude · Codex · Gemini · Antigravity** | Claude 중심 | 프로젝트별 훅 | API 중심 | MCP 클라이언트 |
| **하이브리드 검색 (FTS5 + 로컬 ONNX)** | **지원 (Dual-FTS5 + SIMD + `sqlite-vec` + E5)** | 지원 (Chroma) | FTS5 단독 (벡터 없음) | 벡터 편중 | FTS + 그래프 |
| **3단계 조회 (`목록` → `타임라인` → `쿼리 발췌`)** | **지원 (`queries[]`, `around_id="auto"`, 배치 `get_item(ids, query)`, `backlinks`, `knowledge://stats`)** | 지원 (`search`/`timeline`/`get`) | 스마트 스니펫 (`ctx_search`) | 전체 팩트 반환 | 마크다운 파일 |
| **보안 & 프라이버시 보장** | **CI 제로 텔레메트리 · `<private>` · 12종 시크릿 · BiDi/인젝션 · `0600` DB** | `<private>` 태그 | CI 제로 텔레메트리 · 프록시 공격면 | 클라우드/API 의존 | 로컬 파일 |
| **코드 신선도 & 이중시간 이력** | **`related_files` → `isStale` · `validTo`/`supersededBy`** | 세션 타임라인 | 세션 이벤트 | 버전 관리 | 수동 노트 |
| **결정론적 4-에이전트 `/goal` 훅** | **`solo-goal-harness` 기본 번들 (의존성 0)** | 캡처 훅 | 프록시/압축 훅 | — | — |
| **라이선스** | **MIT** | AGPL-3.0 | ELv2 (소스 공개) | Apache-2.0 | AGPL-3.0 |

---

## 실측 성능 벤치마크

`bench/KnowledgeMcp.Bench` 동일 조건(`--docs 1000 --memories 500 --iterations 200 --repeat 3`, 실 `multilingual-e5-small` ONNX + `sqlite-vec`, Windows x64 CPU) 3회 반복 중앙값:

| 워크로드 (p50 지연시간) | `v2.0.0` 기준선 | `v2.4.0` (비캐시) | `v2.4.0` (`ReadCache`) | 기준선 대비 배수 |
| :--- | :---: | :---: | :---: | :---: |
| 반복 하이브리드 검색 (`search_tech_radar`) | `12.042 ms` | `2.568 ms` (`4.7배`) | **`0.003 ms`** (`3 µs`) | **4,014배** |
| 공유 메모리 조회 (`recall`) | `6.142 ms` | **`0.921 ms`** (`6.7배`) | **`0.004 ms`** (`4 µs`) | **1,536배** |
| 최신 항목 목록 (`get_recent`) | `2.338 ms` | **`0.041 ms`** (`57.0배`) | **`0.003 ms`** (`3 µs`) | **779배** |
| 세션 브리핑 (`get_project_context`) | `0.440 ms` | **`0.199 ms`** (`2.2배`) | **`0.005 ms`** (`5 µs`) | **88배** |
| 웜 하이브리드 검색 (서로 다른 50개 쿼리) | `25.008 ms` | **`2.325 ms`** | — | **10.8배** |
| 2글자 한글/영문 검색 (`AI`, `C#`, `검색`) | `9.092 ms` | **`1.509 ms`** | — | **6.0배** |
| SQLite 연결 오픈 (`open_connection`) | `21.5 µs` (`v2.1`) | **`0.1 µs`** p50 | — | **215배** (`v2.1` 대비) |
| 콜드 첫 검색 (`cold_first_search`) | `~1,256 ms` (`v2.1`) | **`699.35 ms`** | — | **1.8배** (사이드카 `qcache`로 재시작 시 ONNX 로드 우회) |
| 대량 ONNX 인덱싱 (`200 docs`) | `14.71 docs/s` | **`18.44 docs/s`** | — | **1.25배** |

> 700배~4,014배 가속은 프로세스 간 `PRAGMA data_version` + `write_gen`으로 0 ms 정합성이 보장되는 `ReadCache` 반복 조회(`0.003~0.005 ms`) 수치이며, 비캐시 경로에서도 Dual-FTS5(`unicode61 tokenchars '#+'` + `prefix='2'`), 인메모리 SIMD `TensorPrimitives.Dot` 벡터 검색, 물리 연결당 1회 초기화(`open_connection` `215배`), Zero-Copy `OrtValue` ONNX 추론으로 `2.2배~57.0배` 빨라졌습니다.

<details>
<summary>실제 <code>KnowledgeMcp doctor</code> 출력 예시 (하드웨어 프로브 · 콜드/웜 분리 · 임베딩 적합도 표 · 스킬 위생)</summary>

```text
======================================================================
 KnowledgeMcp Doctor — v2.4.0 (win-x64)
======================================================================
 Hardware       : 16 logical cores | X64 (AVX-VNNI, AVX2)
 Memory / Disk  : 18.9 GB avail / 31.6 GB total | 653.5 GB free
 ONNX Tuning    : intra_op=6, inter_op=1, batch_parallel=4
 DB Path        : ~/.knowledge-mcp/knowledge.sqlite
 SQLite WAL     : OK (schema v2, WAL 595.5 KB)
 Knowledge Docs : 384 docs (384 vectorized, 0 orphan vec)
 Agent Memories : 31 active (31 vectorized, 0 orphan vec)
 sqlite-vec     : LOADED
 Local ONNX     : READY (multilingual-e5-small)
 ONNX Latency   : cold=1025.8 ms | warm median=✓ 4.1 ms (384-dim cosine)
 Skill Hygiene  : PASS (3 skills scanned, 0 issues)
 MCP Clients    : Antigravity, Gemini CLI
----------------------------------------------------------------------
 Embedding Fit Matrix (Sidecar RAM budget: 7.57 GB)
 Profile                   Dim    Disk  Est RSS     Latency  Fit       Status
 FTS5-only                   -    0 MB    25 MB    ~ 0.5 ms  Perfect   (supported)
 multilingual-e5-small     384  123 MB   350 MB    ✓ 4.1 ms  Perfect   [ACTIVE]
 EmbeddingGemma-300M       768  300 MB   650 MB   ~ 13.5 ms  Perfect   (future / MRL 384d)
 Qwen3-Embedding-0.6B     1024  600 MB  1200 MB   ~ 28.5 ms  Perfect   (future / MRL 384d)
 BGE-M3                   1024  580 MB  1500 MB   ~ 37.5 ms  Perfect   (future)
 Recommendation : multilingual-e5-small
======================================================================
```
</details>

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

    subgraph Engine["KnowledgeMcp v2.4 (단일 .NET 11 바이너리 · 제로 텔레메트리)"]
        MCP["MCP 툴 9종 + 프롬프트 3종\n+ 템플릿 2종 + knowledge://stats"]
        SEC["ContentSecurityGuard\n<private> · 임시태그 제거 · 12종 시크릿 · BiDi"]
        CACHE["3µs 프로세스 간 ReadCache\n(PRAGMA data_version + write_gen)"]
        RRF["Dual-FTS5 + SIMD 벡터 RRF\nunicode61 + trigram + TensorPrimitives.Dot"]
        ONNX["Zero-Copy OrtValue ONNX\n+ 사이드카 knowledge.qcache.sqlite (₩0)"]
        CLI["CLI: setup --profile · doctor --fix/--json\ncollect · 증분 import/export-notes · embed"]
    end

    subgraph Storage["~/.knowledge-mcp/knowledge.sqlite (WAL · Unix 0600)"]
        DOCS["knowledge_docs\n(고정 rid, 후행 body_md)\nADR, 노트, 기술 레이더"]
        MEM["agent_memories\n(Bitemporal valid_to + 감쇠)\n결정, 함정, 체크포인트"]
        MD["마크다운 볼트\nnotes/*.md <-> [[wikilinks]]"]
    end

    Clients <--> MCP
    MCP --> SEC
    SEC --> CACHE
    CACHE --> RRF
    RRF --> ONNX
    RRF --> DOCS
    RRF --> MEM
    CLI <--> SEC
    CLI <--> DOCS
    CLI <--> MEM
    CLI <--> MD
```

**물리적 테이블 분리:** 정제된 지식·ADR(`knowledge_docs`)과 작업 기억(`agent_memories`)이 별도의 FTS5/`vec0` 테이블을 사용하므로 일시적 작업 기억이 기술 문서 검색 품질을 떨어뜨리지 않습니다.

---

## 번들 4-에이전트 자율 `/goal` 하네스 (`plugins/solo-goal-harness`)

저장소와 모든 OS 릴리즈 아카이브에 함께 포함된 [`plugins/solo-goal-harness`](plugins/solo-goal-harness/README.ko.md)는 순수 Python 표준 라이브러리 훅으로 **Antigravity · Claude Code · Gemini CLI · Codex CLI**를 지원합니다:

- **세션 시작 & 압축 직후 가시적 기억 자동 복원 (`<= 2,048 B`, 시각 없음, 0-LLM):** **일반 세션과 `/goal` 세션 모두**에서 `SessionStart` + `PreCompact` + Gemini `PreCompress`→`BeforeAgent`가 `knowledge.sqlite`를 읽기 전용 조회해 `<knowledge_session_context>`(+ 활성 시 `<solo_goal_state>`)를 주입하고, Claude Code·Gemini CLI 화면에 3~5줄 `systemMessage` 요약 배너를 표시합니다(기억·상태 없을 시 완전 무음, `resume` 중복 방지).
- **선택형 온디바이스 LLM 자동 요약 (`localSummarizer`, 기본 `off`, `₩0`):** `KnowledgeMcp doctor`가 로컬 `ollama` CLI를 자동 감지하며, 활성화 시 `PreCompact`/`SessionEnd`에 비동기 백그라운드 워커(네트워크 import 0개, 비루프백 `OLLAMA_HOST` 차단, `<private>`·12종 시크릿 사전 마스킹)가 핵심 기억(최대 3건)을 `KnowledgeMcp remember --batch-json --stdin`으로 안전 저장합니다.
- **12종 시크릿 스캔 & `<private>` 상태 마스킹:** 파일 쓰기·셸 명령의 12종 시크릿을 원문 노출 없이 차단하고, 세션 상태 파일 저장 전 `<private>` 블록과 시크릿을 자동 마스킹합니다.
- **비신뢰 레포 `verifyCommand` 방화벽 + 셸 테스트 우회 차단:** `init`과 `Stop` 양쪽에서 파괴적 명령·네트워크 유출(`curl`/`wget`/`iwr`/`ssh`/`nc`)·명령 치환(`$(...)`/백틱)·인코딩 PowerShell·`| sh`/`eval`을 차단하며, 활성 `/goal` 중 `--no-verify`, `git commit -n`, `--skip-tests`, `-DskipTests`, `gradle -x test`를 막습니다.
- **정직한 완료 구분 (`completed` vs `incomplete`):** `ownerSessionId`로 서브에이전트 트랩을 막고, `Stop` 재시도 한도 소진 시 `status: "incomplete"`와 `unverifiedReason`을 명시 기록합니다.
- **직교형 스킬 3종:** `goal-harness`, `tdd-slice`(5단계 최소 변경 사다리 + Never-Cut 안전 불변식 + `[PROVEN]`/`[HYPOTHESIS]` 핸드오프), `compound-memory`(증거 기반 기억 + `shortcut:` 부채 추적).

<details>
<summary>정책 프리셋 설정 (<code>balanced</code> 기본 · <code>strict</code> · <code>permissive</code>)</summary>

| 정책 키 | `balanced` (기본) | `strict` | `permissive` |
| :--- | :---: | :---: | :---: |
| `destructiveInteractive` | `force_ask` / `ask` | `deny` | `force_ask` / `ask` |
| `destructiveInGoal` | `deny` | `deny` | `force_ask` / `ask` |
| `secretScanInteractive` | `force_ask` / `ask` | `deny` | `off` |
| `secretScanInGoal` | `deny` | `deny` | `force_ask` / `ask` |
| `outsideWriteInteractive` | `allow` | `force_ask` / `ask` | `allow` |
| `outsideWriteInGoal` | `force_ask` / `ask` | `deny` | `allow` |
| `antiTestSkip` | `deny` | `deny` | `off` |
| `sessionContextMode` | `always` | `always` | `compact-only` |
| `sessionBanner` | `true` | `true` | `true` |
| `localSummarizer` | `off` | `off` | `off` |
| `stopVerify` | `true` | `true` | `true` |
| `maxIdenticalFailures` | `3` | `2` | `5` |

```bash
python plugins/solo-goal-harness/scripts/goal_guard.py config --show
python plugins/solo-goal-harness/scripts/goal_guard.py config --preset strict
```
</details>

---

## MCP Tools (9종 + 프롬프트 3종 + 리소스 3종)

<details open>
<summary>전체 MCP 툴·프롬프트·리소스 명세 (툴 9개 고정 — Zero Tool Bloat)</summary>

### 지식 & 기술 레이더 (`knowledge_docs` — 5종)
| Tool 이름 | 입력 파라미터 | 설명 |
| :--- | :--- | :--- |
| `search_tech_radar` | `query=""`, `kind?`, `limit=5` (최대 10), `detail="standard"\|"compact"`, `queries?` (최대 5개) | Dual-FTS5 + 인메모리 SIMD RRF 검색(Relaxed OR 폴백 및 단일 왕복 `queries[]` 융합), 요약·`estTokens`·`headings` 반환 |
| `get_item` | `id=""`, `section?`, `max_chars=32000`, `query?`, `ids?` (최대 10개), `from_line?`, `line_count?` | 본문(`[500, 32000]` 캡), 배치 다중 조회(`ids`), 라인 슬라이싱(`from_line`/`line_count`), 특정 섹션, **쿼리 기반 스마트 발췌(`query`)** + `headings`·`linkedIds`·역방향 **`backlinks`** 반환 |
| `get_recent` | `kind?`, `since_days=7`, `limit=10`, `detail="standard"\|"compact"` | 최근 항목 요약 목록을 최신순 반환(`estTokens`, `headings` 포함) |
| `get_architecture_note` | `topic`, `limit=5`, `detail="standard"\|"compact"` | `kind='note'` 범위 개인 ADR/트러블슈팅 노트 하이브리드 검색 |
| `add_note` | `title`, `body_md`, `tags?` | `<private>`·임시 태그 제거, 시크릿/BiDi 차단 후 결정적 슬러그 ID로 저장 및 벡터·`doc_links` 백링크 색인 갱신 |

### 멀티 에이전트 공유 메모리 (`agent_memories` — 4종)
| Tool 이름 | 입력 파라미터 | 설명 |
| :--- | :--- | :--- |
| `remember` | `fact`, `category`, `project?`, `supersede_id?`, `ttl_days?`, `slot?`, `related_files?` | 임베딩·저장 전 `<private>`·임시 태그 제거, 12종 시크릿/BiDi/인젝션 차단, 벡터 중복 병합, Bitemporal 이력 보관, `related_files` 신선도 추적 |
| `recall` | `query=""`, `project?`, `category?`, `limit=5`, `include_history=false`, `around_id?` (ID 또는 `"auto"`), `queries?`, `file?`, `date_start?`, `date_end?`, `detail="standard"\|"compact"` | Dual-FTS5 + SIMD RRF 검색(카테고리 감쇠 + `isStale` 감점), `file`/`date` 필터, 다중 쿼리 융합, 또는 **`around_id` / `"auto"` 1-hop 시간순 타임라인** 조회 |
| `get_project_context` | `project`, `limit_per_section=5`, `max_chars=8000` | `[1000, 32000]`자 우선순위 예산 내 세션 브리핑(`activeCheckpoints` 최우선) |
| `forget` | `id` | 기억·체크포인트를 SQLite와 `vec0`에서 즉시 영구 삭제 |

### MCP 프롬프트 & 리소스 (툴 추가 0개)
- **프롬프트:** `session_bootstrap(project)` · `capture_decision(project, summary, related_files?)` · `lean_review(project, scope?)`
- **정적 리소스:** `knowledge://stats` (`application/json` — 캐시 적중률, 추정 토큰 절감량, SIMD 벡터 인덱스 모드, WAL·사이드카 `qcache` 통계)
- **리소스 템플릿:** `knowledge://item/{id}` (`text/markdown`) · `knowledge://context/{project}` (`application/json`)
</details>

---

## 멀티 에이전트 수동 설정 · ONNX 모델 비교 · CLI

<details>
<summary>클라이언트별 수동 설정 (Claude Code · Codex CLI · Gemini CLI · Antigravity) 및 2줄 규칙</summary>

### Claude Code
```bash
claude mcp add -s user knowledge -- ~/.knowledge-mcp/KnowledgeMcp serve --db ~/.knowledge-mcp/knowledge.sqlite
claude plugin marketplace add tjdskaqks/knowledge-mcp
claude plugin install solo-goal-harness@knowledge-mcp-marketplace
```

### OpenAI Codex CLI (`~/.codex/config.toml`)
```toml
[mcp_servers.knowledge]
command = "/Users/<you>/.knowledge-mcp/KnowledgeMcp" # Windows: C:\\Users\\<you>\\.knowledge-mcp\\KnowledgeMcp.exe
args = ["serve", "--db", "/Users/<you>/.knowledge-mcp/knowledge.sqlite"]
```

### Gemini CLI
```bash
gemini mcp add -s user --trust knowledge "$HOME/.knowledge-mcp/KnowledgeMcp" -- serve --db "$HOME/.knowledge-mcp/knowledge.sqlite"
```

### Antigravity / Claude Desktop (`mcp_config.json`)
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
2. 검증된 `preference`, `decision`, `gotcha`, `handoff`, `checkpoint`는 `remember`로 1~2문장 이내 기록한다(코드 관련 기억은 `related_files` 포함, 민감 정보는 `<private>`로 감싸기).
```
</details>

<details>
<summary>로컬 ONNX 임베딩 모델 비교 및 CLI·테스트 명령어</summary>

| 모델 | 크기 (양자화 기준) | 한국어·코드 검색 품질 | 로컬 CPU 부담 | 추천 시나리오 |
| :--- | :--- | :---: | :---: | :--- |
| **`multilingual-e5-small`** *(기본 내장)* | 118M (~123 MB, 384d) | 중상 (FTS5 보조 최적) | **매우 낮음** (`~5.5 ms` 웜) | 일반 노트북 CPU · 100~5,000건 개인 지식 DB |
| **`EmbeddingGemma-300M`** *(향후)* | ~300M (~300 MB) | **상** (Matryoshka 768→384d) | 낮음~중간 | 경량 업그레이드 1순위 |
| **`Qwen3-Embedding-0.6B`** *(향후)* | ~600M (~600 MB, ~1.2 GB RAM) | **최상** (32K 컨텍스트) | 중간 (Apple Silicon 쾌적) | 대규모 한국어 문서 시맨틱 검색 |
| **`BGE-M3`** *(향후)* | 568M (~580 MB+) | 상 | 높음 | 복합 검색 파이프라인 |

```bash
KnowledgeMcp setup [--profile auto|fts5|e5-small] [--skip-model] [--force-model] [--no-plugin] [--dry-run] [--clients=...] [--ram-mb <MB>]
KnowledgeMcp doctor [--db <path>] [--json] [--ram-mb <MB>]
KnowledgeMcp serve [--db <path>]
KnowledgeMcp collect [--db <path>]
KnowledgeMcp import-notes <dir> [--db <path>]
KnowledgeMcp export-notes <out-dir> [--notes-only] [--db <path>]
KnowledgeMcp embed [--db <path>] [--reindex]
KnowledgeMcp remember [--category <cat>] [--project <slug>] [--slot <slot>] [--ttl-days <N>] [--fact <text> | --stdin] [--batch-json] [--no-embed] [--db <path>]

# 전체 테스트 실행 (.NET + Python 플러그인)
dotnet test KnowledgeMcp.sln
python -m unittest discover -s plugins/solo-goal-harness/scripts -p "test_*.py" -v

# 로컬 성능 벤치마크 실행 (임시 합성 DB 사용)
dotnet run -c Release --project bench/KnowledgeMcp.Bench -- --docs 1000 --memories 500 --iterations 200 --repeat 3
```

**사전 빌드 지원 플랫폼:** Windows x64 (`win-x64`, `vec0.dll`) · macOS Apple Silicon (`osx-arm64`, `vec0.dylib`, ad-hoc 서명) · Linux x64 (`linux-x64`, `vec0.so`) · Linux ARM64 (`linux-arm64`, `vec0.so`).
</details>

<details>
<summary>변경 이력 (<code>v2.3.0</code> → <code>v1.0.0</code>) 및 포지셔닝 문서</summary>

- 제품 포지셔닝 SSOT: [`.agents/product-marketing.md`](.agents/product-marketing.md)
- 보안 정책 및 위협 모델: [`SECURITY.md`](SECURITY.md)

### `v2.3.0` — Claude-Mem + Context-Mode 장점 흡수, 보안 강화 & CI 제로 텔레메트리 감사
- **보안 강화 & CI 제로 텔레메트리 (`SECURITY.md`, `SecurityEnforcementTests.cs`)**: `serve` 실행 경로와 `goal_guard.py`의 외부 네트워크 호출 0건을 CI에서 정적 검증; 시크릿 탐지를 8종 → **12종**(Stripe·HuggingFace·npm·비밀번호 포함 DB URI 추가)으로 C#/Python 동시 확장; `remember`/`add_note`/`import-notes`/`export-notes` 저장·임베딩 전 `<private>...</private>` 마스킹(닫히지 않은 태그도 Fail-Closed) 및 재귀 훅 태그 제거; Linux/macOS DB 파일 `0600` 권한 잠금, `export-notes` 경로 탈출 차단, 모델 다운로드 HTTPS 외부 URI 검증 추가.
- **Claude-Mem 2단계 타임라인 & Context-Mode 스마트 발췌 (툴 9개 유지)**: `recall(..., around_id?)` 시간순 전후 맥락 조회(`ReadCache` 공유 + 읽기 시점 보안 정화) 및 `get_item(..., query?)` 헤딩 인식 쿼리 발췌(10 KB+ 문서 80% 이상 토큰 절감) 추가.
- **`solo-goal-harness v2.3.0`**: `init`·`Stop` 양쪽에 비신뢰 레포 `verifyCommand` 인젝션 방화벽 적용, 12종 시크릿 동기화, 상태 파일 저장 전 `<private>`·시크릿 자동 마스킹, `recent_edits` 포함 우선순위 가중 `<= 2,048 B` `<solo_goal_state>` 복구 블록 적용 (자동화 테스트 **99/99** 통과: `.NET` 75 + `Python` 24).

### `v2.2.0` — 공유 메모리 보안 가드, 하드웨어 적합도 매트릭스 (`doctor --json`), 콜드스타트 안전화 & 증거 기반 하네스
- `ContentSecurityGuard`(8종 시크릿/BiDi/인젝션 쓰기 차단 + 읽기 `[BLOCKED]` 무력화), 개인 노트 가산(`+0.0005`), 제로 의존성 `HardwareProbe` + `EmbeddingFitEvaluator` + ONNX 자동 튜닝 + `doctor --json` + `setup --profile=auto` + `SkillHygieneScanner`, 고아 `-wal`/`-shm` 및 동시 콜드스타트 재시도, `get_project_context(max_chars)`, `lean_review` 프롬프트, `solo-goal-harness v2.2.0` 추가.

### `v2.1.0` — 스키마 v1 성능 혁신, 프로세스 간 캐시, Bitemporal 이력, MCP 프롬프트/리소스 & 4-에이전트 시크릿 스캔
- 스키마 v1 마이그레이션, `write_gen` 기반 `ReadCache`(반복 검색 `401배` / `recall` `279배` / 비캐시 `get_recent` `43.3배`), Bitemporal 이력 + 카테고리 감쇠, `detail="compact"`, MCP 프롬프트/리소스, 8종 시크릿 스캔, Gemini/Codex 네이티브 훅 추가.

### `v2.0.0` / `v1.2.0` / `v1.1.0` / `v1.0.0`
- `v2.0.0`: 30초 1줄 설치(`setup`/`doctor`), `estTokens`/`headings`, `[[wikilinks]]`, `related_files` → `isStale`, `export-notes`, 4-에이전트 하네스, 3-OS CI, `linux-arm64`.
- `v1.2.0`: `checkpoint` 슬롯 덮어쓰기, 초기 `solo-goal-harness`.
- `v1.1.0`: 물리 분리 공유 메모리 4종 + 로컬 ONNX 중복 병합.
- `v1.0.0`: 단일 바이너리 `.NET 11` STDIO MCP 서버 + 하이브리드 RRF 검색.
</details>

---

## 라이선스

[MIT](LICENSE)
