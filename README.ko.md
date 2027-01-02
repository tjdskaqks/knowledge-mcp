# KnowledgeMcp

[English](README.md) | **한국어**

[![Latest Release](https://img.shields.io/github/v/release/tjdskaqks/knowledge-mcp?display_name=tag&color=512BD4)](https://github.com/tjdskaqks/knowledge-mcp/releases/latest)
[![CI](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![MCP Tools](https://img.shields.io/badge/MCP%20Tools-9%20(Zero%20Bloat)-10B981)](#mcp-tools-9종--프롬프트-3종--리소스-3종)
[![Zero Telemetry](https://img.shields.io/badge/Telemetry-0%20(CI%20Enforced)-0EA5E9)](SECURITY.md)

### Claude Code · Codex CLI · Gemini CLI · Antigravity가 하나의 로컬 기억을 `₩0`에 공유합니다 — CI로 검증된 제로 텔레메트리.

세션이 압축되거나 코딩 에이전트를 바꿀 때마다 아키텍처와 과거 버그 원인을 다시 설명하지 마세요. `KnowledgeMcp v2.9.1`은 하이브리드 검색(**SQLite WAL + Dual-FTS5(`unicode61`+`trigram`) + 테이블 분리 인메모리 SIMD `TensorPrimitives.Dot` + `sqlite-vec` + Zero-Copy 로컬 CPU ONNX**), **기기 간 append-only Op-Log 동기화(`sync --dir`, 메모리·노트 통합 및 선택적 AEAD 암호화)**, **`consolidate` 오프라인 정비 및 `recall(as_of)` 시점 질의**, **세션 시작/압축 직후 가시적 기억 복원 배너**, **옵트인 온디바이스 LLM(`qwen3.5:4b --think=false`) 자동 요약**, 그리고 **4-에이전트 자율 `/goal` 안전 하네스**를 단일 `.NET 11` 바이너리에 담았습니다 — Docker·클라우드 API 과금 없이 캐시 조회 **`0.004 ms` (`4 µs`)**, 비캐시 세션 브리핑 **`0.273 ms`**(`v2.9.0` 실측)로 동작합니다.

**[30초 1줄 설치](#30초-1줄-설치)** · **[최신 릴리즈 다운로드](https://github.com/tjdskaqks/knowledge-mcp/releases/latest)** · **[온디바이스 자동 요약](#온디바이스-llm-자동-요약-모델-선택-가이드-0)** · **[왜 KnowledgeMcp인가](#왜-knowledgemcp인가)** · **[실측 벤치마크](#실측-성능-벤치마크-v290)** · **[보안 아키텍처](SECURITY.md)**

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

# 멀티모달 문서 증분 임포트 (온디바이스 LLM 없이도 PDF·Excel·CSV·Word·PPT·SVG·스캔 PDF·이미지 OS OCR 완동작)
~/.knowledge-mcp/KnowledgeMcp import ./docs --prune
~/.knowledge-mcp/KnowledgeMcp import ./docs --ocr      # 온디바이스 LLM 없이 내장 OS OCR (WinRT/Apple Vision/Tesseract, ~0.5초)
~/.knowledge-mcp/KnowledgeMcp import ./docs --vision   # 로컬 Ollama (qwen3.5:4b) 비전 요약+OCR (미설치 시 자동 OS OCR 폴백)
~/.knowledge-mcp/KnowledgeMcp import ./pricing.xlsx    # 단일 파일 즉시 인덱싱

# 기기 간 append-only Op-Log 동기화 (전송 수단 자유: git · Syncthing · 공유 폴더)
~/.knowledge-mcp/KnowledgeMcp sync --dir ./sync-dir --dry-run
~/.knowledge-mcp/KnowledgeMcp sync --dir ./sync-dir --json

# 오프라인 검색·가드레일 평가 하네스 (골든셋: 문서 4건 · 메모리 4건 · 한/영 쿼리 8건)
~/.knowledge-mcp/KnowledgeMcp eval
~/.knowledge-mcp/KnowledgeMcp eval --json
```
</details>

---

## 실전에서 체감하는 핵심 기능

- **1. 세션 시작·압축 직후 가시적 기억 복원 + 3단계 점진적 조회 (`Index` → `Timeline` → `Batch/Query 발췌`)**
  - **세션 시작/압축 즉시 복원 (`0-LLM`, `<= 2,048 B`):** 일반 세션과 `/goal` 세션 모두에서 `SessionStart`·`PreCompact`·Gemini `PreCompress`→`BeforeAgent`가 `knowledge.sqlite`를 읽기 전용으로 조회해 화면에 3~5줄 배너를 띄우고 에이전트 컨텍스트에 복원합니다:
    ```text
    [KnowledgeMcp · knowledge-mcp] compact 복원: 체크포인트 1건 · 결정/함정 3건 · 전역 선호 1건
      • [checkpoint] v2.6.0 9개 MCP 툴 감사 및 dual write_gen 분리 완료; 다음: 3-OS CI 검증
      • [decision] 온디바이스 자동 요약은 qwen3.5:4b --think=false (3.3 GB) 사용
      • [gotcha] Windows cp949 stdin 방지를 위해 UTF-8 StreamReader 명시 필수
    ```
  - **1~3단계 점진적 조회 (툴 9개 고정):** `search_tech_radar`·`recall`의 `queries[]`(병렬 RRF 융합, 최대 5개) → `recall(around_id="mem:..." | "auto")` 1-hop 시간순 타임라인 → `get_item(ids, section | from_line | query)` 배치/핀포인트 발췌(10 KB+ 문서 80% 이상 토큰 절감)와 배치 `backlinks`, 정적 리소스 `knowledge://stats`를 제공합니다.
- **2. 기기 간 Op-Log 동기화, 스키마 v3 무결성 코어 & 오프라인 평가 하네스 (`v2.8.0`)**
  - **기기별 Append-Only Op-Log 동기화 (`sync --dir [--dry-run] [--json]`):** 각 기기가 자기 파일(`oplog-<device>.jsonl`)에만 append하므로 파일 쓰기 충돌이 발생하지 않습니다. 전송 수단은 git·Syncthing·공유 폴더 중 자유롭게 선택할 수 있습니다. 동기화 전 온라인 SQLite 스냅샷을 자동 생성하고, 동시 분기 충돌은 `sync_conflicts`에 격리하며, 수신 op마다 `ContentSecurityGuard`를 재적용하고, FTS5/임베딩은 동기화에서 제외해 기기별로 재계산합니다. `export-notes`는 마크다운 백업·이식 용도로 사용합니다.
  - **스키마 v3 무결성 코어:** 단조 ULID + HLC(Hybrid Logical Clock) + `slot_version` CAS + tombstone(`deleted_at`)을 적용해 오래된 쓰기는 덮어쓰지 않고 `supersededBy` 이력으로만 남깁니다.
  - **조용한 손실 금지 & 가드레일:** `remember` 요약은 `<= 500자`를 유지하고 초과 입력은 LLM 없이 결정론적으로 상세 문서로 무손실 분리(`wasSplit`/`detailDocId`)합니다. 유사 메모리는 차단 대신 설정 가능 임계값(`KNOWLEDGE_MCP_SIMILAR_THRESHOLD`) 기반 `similarIds` 경고를 반환하며, 배너 예산 패커가 `pinned` → 활성 슬롯 → 최근성 → `reuse_count` 순으로 `<= 2,048 B` 안에 채웁니다.
  - **오프라인 평가 하네스 (`eval [--json]`):** 내장 골든셋(**문서 4건 + 시드 메모리 4건, 한/영 쿼리 8건**, 인메모리 SQLite Dual-FTS5 경로)에서 **`Recall@5 100.0%`**, **`MRR 1.000`**, 중복·모순 가드, 배너 **`440 B` (~147 tok)**를 측정해 임계값·모델 변경 전 검증 기준으로 삼습니다.
- **3. 테이블 분리 마이크로초(`4 µs`) 크로스 프로세스 캐시 + 단일 `UNION ALL` 브리핑 + 인메모리 SIMD**
  - `doc_write_gen`과 `mem_write_gen`을 물리적으로 분리해 `remember()` 호출 시에도 `knowledge_docs` `ReadCache`와 문서 SIMD 벡터 스냅샷이 무효화되지 않습니다. `get_project_context`는 4개 순차 쿼리를 단일 `UNION ALL` SQL로 통합해 비캐시 **`0.328 ms`**, 캐시 **`0.006 ms`**에 응답합니다.
  - 순수 `.NET 11` `HardwareProbe`가 CPU 코어·SIMD(`AVX-VNNI`/`AVX2`/`NEON`)·OS RAM·로컬 `ollama` 런타임을 감지해 Zero-Copy `OrtValue` ONNX 스레드를 자동 튜닝(`✓ 3.4 ms` 웜 중앙값)하고 `doctor`에 임베딩·로컬 LLM 준비 상태를 출력합니다.
- **4. 보안 최우선 설계 & CI 강제 제로 텔레메트리 ([`SECURITY.md`](SECURITY.md))**
  - **CI 정적 제로 텔레메트리 감사:** `SecurityEnforcementTests.cs`가 Linux·macOS·Windows CI에서 매 커밋마다 `src/KnowledgeMcp/`와 `goal_guard.py` 소스를 전수 검사해 `serve` 중 외부 네트워크 호출과 훅 스크립트 네트워크 import가 **0건**임을 증명합니다.
  - **`<private>` 임베딩 전 SIMD 마스킹 & Fail-Closed 태그 제거:** `SearchValues<string>` 고속 경로로 `<private>`·`<solo_goal_state>`·`<knowledge_session_context>`·`<claude-mem-context>`·`<persisted-output>`·`<system-reminder>`(모두 미닫힘 시 Fail-Closed)을 임베딩·저장 전에 제거합니다.
  - **12종 시크릿 + BiDi·프롬프트 인젝션 방어:** `fact`·`title`·`body_md`·`tags` 전 경로에서 12종 시크릿(실제 값 비노출), BiDi 스푸핑(`\u200E`/`\u200F`/`\u2060` 포함), 프롬프트 인젝션을 쓰기 시 차단하고, 기존·이웃 벡터(`SimilarExisting`) 변조 행은 읽기 시 `[BLOCKED: ...]`로 무력화하며 Unix DB 권한을 `0600`으로 잠급니다.
- **5. 증거 기반 4-에이전트 자율 `/goal` 하네스 + 옵트인 온디바이스 LLM 자동 요약 (`₩0`)**
  - 번들 `plugins/solo-goal-harness`가 **Antigravity · Claude Code · Gemini CLI · Codex CLI**에서 파괴적 명령, 12종 시크릿 유출(`apply_patch` 삭제 라인 오탐 방지), 셸 테스트 우회(`--no-verify`, `-DskipTests` 등), 악성 `verifyCommand`를 차단하며, 프로젝트 스코프 `PreToolUse(Read)` 파일 힌트(`<= 300 B`)를 제공합니다.
- **6. 로컬 멀티모달 문서 인덱싱 (`v2.7.0` 도입 · 온디바이스 LLM 없이도 PDF · Excel · Office · CSV · SVG · 스캔 PDF · 이미지 OS OCR 지원)**
  - `KnowledgeMcp import <파일-또는-폴더>` 한 줄로 `.md`·`.txt`·`.pdf`(스캔 PDF 자동 OCR 포함)·`.xlsx`·`.csv`/`.tsv`·`.docx`·`.pptx`·`.svg`와 이미지(`.png`/`.jpg`/`.webp`/`.gif`/`.bmp`)를 구조화된 마크다운(`## Page N`, `## Sheet: <이름>`, `## Slide N`, `## Extracted Text`)으로 정규화해 저장합니다.
  - **온디바이스 LLM(Ollama) 없어도 완벽 동작:** 텍스트 문서·엑셀·PDF는 LLM 없이 순수 코드로 파싱되며, 이미지·스캔 PDF는 **`--ocr`**(또는 `--vision` 미설치 시 자동 폴백)으로 **Windows 내장 `Windows.Media.Ocr`(~0.5초) · macOS 내장 Apple Vision · Linux `tesseract` CLI**를 통해 `₩0` 오프라인 OCR을 수행합니다. Ollama(`qwen3.5:4b`)가 설치된 PC에서는 `--vision`으로 다이어그램·UI 의미 요약까지 확장할 수 있습니다.
  - **MCP 툴 9개 고정 · 스키마 v3 · SQLite 바이너리 BLOB 0개**: 저장 직후 `search_tech_radar`·`get_item(section="Sheet: Pricing" | "Page 2", query="...")`로 대용량 PDF/엑셀의 필요한 시트·페이지·문단만 토큰을 80%+ 절감하며 조회할 수 있고, XXE·ZIP-폭탄·경로 탈출·시크릿·이미지 프롬프트 인젝션 방어가 자동 적용됩니다.

---

## 로컬 멀티모달 문서 지원 매트릭스 (`v2.7.0` 도입)

| 포맷 | 추출 방식 (온디바이스 LLM 필요 여부) | 추가 의존성 | 생성 구조 (`get_item(section)` 지원) | 보안·성능 가드 |
| :--- | :--- | :---: | :--- | :--- |
| **Markdown / Text** (`.md`, `.txt`) | 네이티브 UTF-8 (**LLM 불필요**) | 0 (BCL) | 원문 헤딩·프론트매터·`[[wikilinks]]` | `<private>` + 12종 시크릿 + BiDi 제거 |
| **Excel** (`.xlsx`) | 순수 BCL OOXML ZIP+XML (**LLM 불필요**) | 0 (BCL) | `## Sheet: <이름>` + 마크다운 표 (날짜·희소 열 지원) | XXE 차단 · ZIP-폭탄 바이트 제한 · 시트/행 상한 |
| **CSV / TSV** (`.csv`, `.tsv`) | RFC 4180 파서 (**LLM 불필요**) | 0 (BCL) | `## Table Data` + 마크다운 표 | 따옴표/줄바꿈/파이프 이스케이프 · 500행 상한 |
| **Word / PPT** (`.docx`, `.pptx`) | 순수 BCL OOXML ZIP+XML (**LLM 불필요**) | 0 (BCL) | 헤딩/표/목록 · `## Slide N` + `### Speaker Notes` | XXE 차단 · ZIP-폭탄/경로 탈출 차단 |
| **PDF / 스캔 PDF** (`.pdf`) | `PdfPig` + 스캔 페이지 자동 OS OCR (**LLM 불필요**) | 순수 관리형 1개 | `## Page N` (읽기 순서 유지, 스캔 PDF 최대 20p 자동 OCR) | AcroForm 미호출 · 200p/50 MB/480 KB 상한 · 암호화 안전 스킵 |
| **SVG** (`.svg`) | 순수 BCL `XmlReader` (**LLM 불필요**) | 0 (BCL) | `## SVG Metadata` · `## SVG Text Content` | `DtdProcessing.Prohibit` XXE 차단 |
| **래스터 이미지** (`.png`/`.jpg`/`.webp`/`.gif`/`.bmp`) | `--ocr` OS 내장 OCR(WinRT/Apple Vision/Tesseract, **LLM 불필요**, ~0.5초) · 선택 `--vision` (로컬 Ollama, 미설치 시 OS OCR 자동 폴백) | 0 (OS 내장/CLI) | `## Image Metadata` + `## Extracted Text` / `## Visual Analysis` | 환경변수/`ArgumentList` 명령 인젝션 차단 · 비루프백 `OLLAMA_HOST` 차단 · OCR 시크릿/프롬프트 인젝션 무력화 · 변경 없으면 재실행 0회 |

---

## 온디바이스 LLM 자동 요약 모델 선택 가이드 (`₩0`)

기본값(`localSummarizer=off`)은 **LLM 호출 0회**로 동작합니다. 로컬 Ollama를 설치해 `localSummarizer=ollama`를 켜면 `PreCompact`·`SessionEnd` 시 `claude-mem`처럼 백그라운드에서 핵심 기억(최대 3건)을 자동 요약 저장합니다 — **클라우드 과금 `₩0`, 비루프백 `OLLAMA_HOST` Fail-Closed 차단, `<private>`·12종 시크릿 사전 마스킹**.

| 온디바이스 모델 | 디스크 크기 | 권장 PC 사양 | 한국어 + JSON 추출 품질 | 16스레드 CPU 실측 (`i7-1360P`, 32 GB) | 추천 등급 |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **`qwen3.5:4b`** *(`--think=false`)* | **3.3 GB** | **16~32 GB RAM** (외장 GPU 불필요) | **최상** (256K 컨텍스트 · 한국어/코드 최강) | **웜 `9.8초` / 콜드 `21.2초`** (`✓ 실측`) | **1순위 기본 추천** |
| **`qwen3.5:2b`** *(`--think=false`)* | 1.9 GB | 8~16 GB RAM | 상 | ~5~8초 (추정) | 초경량 추천 |
| **`qwen2.5:3b`** | 1.9 GB | 8~16 GB RAM | 중상 (비추론형, 안정적 JSON) | ~6~9초 (추정) | 안정 폴백 |
| `gemma4:e2b` | 4.6~7.2 GB | 16~32 GB RAM | 중상 (멀티모달 오버헤드 존재) | 느림 (비전/오디오 가중치 포함) | 텍스트 요약 비효율 |
| `qwen4:35b-a3b` | ~36~37 GB | **64 GB+ RAM / 고사양 GPU** | 최상급 | 32 GB RAM 초과 (스왑 발생) | 워크스테이션 전용 |

> **왜 `--think=false`가 필수인가요?** `Qwen 3.5`는 기본값이 사고(`<think>`) 모드라 CPU에서 50~80초를 소모합니다. `solo-goal-harness v2.6`은 자동으로 `ollama run --think=false`를 호출하고 잔여 `<think>...</think>` 블록을 JSON 파싱 전에 제거하며, `nomic-embed-text`·`bge-m3`·`qwen3-embedding` 같은 임베딩 전용 모델은 자동 제외합니다.
> **RAM 관리 팁:** Ollama는 기본 `keep_alive`(약 5분) 유휴 후 `qwen3.5:4b`(~3.3 GB)를 자동으로 RAM에서 해제하며, 필요 시 `ollama stop qwen3.5:4b`로 즉시 비울 수 있습니다.

```bash
# 1) 경량 로컬 모델 1개 다운로드 (16~32 GB RAM 기준)
ollama pull qwen3.5:4b

# 2) 온디바이스 자동 요약 활성화 + doctor 확인
python ~/.gemini/config/plugins/solo-goal-harness/scripts/goal_guard.py config --set localSummarizer=ollama --set localLlmModel=qwen3.5:4b
~/.knowledge-mcp/KnowledgeMcp doctor
```

---

## 왜 KnowledgeMcp인가?

`claude-mem`, `context-mode`, `OpenMemory`, `Basic Memory`, `llmfit`, `ponytail`, `hermes-agent`의 검증된 강점만 MIT 단일 바이너리로 통합하고, 추가 LLM 과금과 무거운 런타임 의존성은 제거했습니다:

| 핵심 역량 | **KnowledgeMcp** | `claude-mem` | `context-mode` | `OpenMemory` / `Mem0` | `Basic Memory` |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **런타임 무게** | **단일 바이너리(`.NET 11`) + SQLite 1개** | Node + SQLite + Chroma | Node 24 + SQLite + Git Bash | Python + Docker + 벡터 DB | Python + SQLite + MD |
| **메모리 추출 추가 LLM 비용** | **`₩0` (기본 0회 · 옵트인 로컬 `qwen3.5:4b` ₩0)** | 클라우드 백그라운드 LLM 호출 | `₩0` | 매 턴 LLM 추출 비용 | `₩0` |
| **멀티 에이전트 동시 공유** | **Claude · Codex · Gemini · Antigravity** | Claude 중심 | 프로젝트별 훅 | API 중심 | MCP 클라이언트 |
| **하이브리드 검색 (FTS5 + 로컬 ONNX)** | **지원 (Dual-FTS5 + SIMD + `sqlite-vec` + E5)** | 지원 (Chroma) | FTS5 단독 (벡터 없음) | 벡터 편중 | FTS + 그래프 |
| **3단계 조회 (`목록` → `타임라인` → `쿼리 발췌`)** | **지원 (`queries[]`, `around_id="auto"`, 배치 `get_item(ids, query)`, `backlinks`, `knowledge://stats`)** | 지원 (`search`/`timeline`/`get`) | 스마트 스니펫 (`ctx_search`) | 전체 팩트 반환 | 마크다운 파일 |
| **보안 & 프라이버시 보장** | **CI 제로 텔레메트리 · `<private>` · 12종 시크릿 · BiDi/인젝션 · `0600` DB** | `<private>` 태그 | CI 제로 텔레메트리 · 프록시 공격면 | 클라우드/API 의존 | 로컬 파일 |
| **코드 신선도 & 이중시간 이력** | **`related_files` → `isStale` · `validTo`/`supersededBy`** | 세션 타임라인 | 세션 이벤트 | 버전 관리 | 수동 노트 |
| **기기 간 동기화** | **Op-Log 파일 동기화 (`sync --dir`, 서버 0)** | — | — | — | — |
| **결정론적 4-에이전트 `/goal` 훅** | **`solo-goal-harness` 기본 번들 (의존성 0)** | 캡처 훅 | 프록시/압축 훅 | — | — |
| **라이선스** | **MIT** | AGPL-3.0 | ELv2 (소스 공개) | Apache-2.0 | AGPL-3.0 |

---

## 실측 성능 벤치마크 (`v2.9.0`)

`v2.9.0` 기준 [`bench/KnowledgeMcp.Bench`](bench/KnowledgeMcp.Bench)(`--docs 1000 --memories 500 --iterations 200 --repeat 3`, 실 `multilingual-e5-small` ONNX + `sqlite-vec`, Windows 11 x64 `i7-1360P` 16T CPU, 32 GB RAM) 및 [`scripts/bench_v29.ps1`](scripts/bench_v29.ps1)(`-Repeats 5`, 콜드 CLI 프로세스 중앙값) 실측치:

| 워크로드 (p50 중앙값) | `v2.0.0` 기준선 | `v2.9.0` (비캐시) | `v2.9.0` (`ReadCache`) | 배수 / 비고 |
| :--- | :---: | :---: | :---: | :--- |
| 반복 하이브리드 검색 (`search_tech_radar`) | `12.042 ms` | `2.459 ms` (`4.9배`) | **`0.004 ms`** (`4 µs`) | **3,010배** |
| 공유 메모리 조회 (`recall`) | `6.142 ms` | **`0.907 ms`** (`6.8배`) | **`0.004 ms`** (`4 µs`) | **1,535배** |
| 최신 항목 목록 (`get_recent`) | `2.338 ms` | **`0.039 ms`** (`59.9배`) | **`0.003 ms`** (`3 µs`) | **779배** |
| 세션 브리핑 (`get_project_context`, 단일 `UNION ALL`) | `0.440 ms` | **`0.273 ms`** | **`0.006 ms`** (`6 µs`) | **73배** |
| 웜 하이브리드 검색 (서로 다른 50개 쿼리) | `25.008 ms` | **`2.117 ms`** | — | **11.8배** |
| 2글자 한글/영문 검색 (`AI`, `C#`, `검색`) | `9.092 ms` | **`1.361 ms`** | — | **6.7배** |
| 30 KB 문서 단건 조회 (`get_item`) | — | **`0.103 ms`** | — | 서브밀리초 |
| ONNX 쿼리 임베딩 (`multilingual-e5-small`) | — | **`3.436 ms`** (p95 `4.390 ms`) | — | 메모리 사용량 **`319.0 MB` RSS** |
| SQLite 연결 오픈 (`open_connection`) | `21.5 µs` (`v2.1`) | **`0.2 µs`** p50 | — | **107배** (`v2.1` 대비) |
| 콜드 첫 검색 (`cold_first_search`) | `~1,256 ms` (`v2.1`) | **`753.10 ms`** | — | **1.7배** (`v2.6.0` 대비 +20 ms, 스키마 v3 초기화) |
| **v2.9.0 CLI:** `sync --dry-run --no-embed` (166 ops + dedupe) | — | **`424.54 ms`** | — | **`391.0 ops/sec`** (콜드 CLI 프로세스) |
| **v2.9.0 CLI:** `consolidate --dry-run` (1,338 docs, 50 mems) | — | **`248.24 ms`** | — | 콜드 CLI 프로세스 중앙값 |
| **v2.9.0 CLI:** `eval` (한/영 8쿼리 + 440 B 배너) | — | **`377.38 ms`** | — | 인메모리 SQLite, `Recall@5 100.0%` |
| **v2.9.0 CLI:** `doctor --sync` (실 DB + 166-op 폴더) | — | **`383.80 ms`** | — | 상태 해시 + 드라이런 어긋남 점검 |
| 온디바이스 자동 요약 (`qwen3.5:4b --think=false`) | — | **웜 `9.8 s`** (콜드 `21.2 s`) | — | **클라우드 비용 `₩0`** (`v2.6.0` `i7-1360P` 실측) |

> **`v2.6.0` 대비 변화:** 동일 조건에서 웜 하이브리드 검색(`2.510 → 2.117 ms`), `recall`(`1.131 → 0.907 ms`), `get_project_context`(`0.328 → 0.273 ms`)가 소폭 개선되었고, `cold_first_search`(`732.44 → 753.10 ms`)는 스키마 v3 메타 초기화로 약 20 ms 증가했습니다. 779배~3,010배 가속은 `PRAGMA data_version` + 테이블별 `doc_write_gen`/`mem_write_gen` `ReadCache` 반복 조회(`0.003~0.006 ms`) 기준입니다.

<details>
<summary>실제 <code>KnowledgeMcp doctor</code> 출력 예시 (<code>v2.8.0</code> · 스키마 v3 · 하드웨어 프로브 · <code>Local LLM</code> / <code>Local OCR</code> · 임베딩 적합도 표 · 스킬 위생)</summary>

```text
======================================================================
 KnowledgeMcp Doctor — v2.8.0 (win-x64)
======================================================================
 Hardware       : 16 logical cores | X64 (AVX-VNNI, AVX2)
 Memory / Disk  : 17.2 GB avail / 31.6 GB total | 635.6 GB free
 ONNX Tuning    : intra_op=6, inter_op=1, batch_parallel=4
 DB Path        : ~/.knowledge-mcp/knowledge.sqlite
 SQLite WAL     : OK (schema v3, WAL 120.7 KB)
 Knowledge Docs : 1338 docs (1338 vectorized, 0 orphan vec)
 Agent Memories : 47 active (47 vectorized, 0 orphan vec)
 sqlite-vec     : LOADED
 Local ONNX     : READY (multilingual-e5-small)
 ONNX Latency   : cold=1133.6 ms | warm median=✓ 3.4 ms (384-dim cosine)
 Skill Hygiene  : PASS (3 skills scanned, 0 issues)
 MCP Clients    : Antigravity, Gemini CLI
 Local LLM      : READY (ollama: qwen3.5:4b [vision] — enable via 'goal_guard.py config --set localSummarizer=ollama --set localLlmModel=qwen3.5:4b')
 Local OCR      : READY (Windows.Media.Ocr built-in — zero LLM required)
 Import Formats : .md, .txt, .pdf (+scanned OCR), .xlsx, .csv/.tsv, .docx, .pptx, .svg, images (--ocr | --vision)
----------------------------------------------------------------------
 Embedding Fit Matrix (Sidecar RAM budget: 6.90 GB)
 Profile                   Dim    Disk  Est RSS     Latency  Fit       Status
 FTS5-only                   -    0 MB    25 MB    ~ 0.5 ms  Perfect   (supported)
 multilingual-e5-small     384  123 MB   350 MB    ✓ 3.4 ms  Perfect   [ACTIVE]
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

    subgraph Engine["KnowledgeMcp v2.9.1 (단일 .NET 11 바이너리 · 제로 텔레메트리)"]
        MCP["MCP 툴 9종 + 프롬프트 3종\n+ 템플릿 2종 + knowledge://stats"]
        SEC["ContentSecurityGuard (SIMD)\n<private> · Fail-Closed 태그 · 12종 시크릿 · BiDi"]
        CACHE["4µs 테이블 분리 ReadCache\n(PRAGMA data_version + doc/mem_write_gen)"]
        RRF["Dual-FTS5 + SIMD 벡터 RRF\n+ 단일 UNION ALL get_project_context"]
        ONNX["Zero-Copy OrtValue ONNX (3.4ms)\n+ 사이드카 qcache + 옵트인 Ollama qwen3.5:4b"]
        CLI["CLI: setup · doctor · sync --dir · eval\ncollect · remember --batch-json · import/export"]
    end

    subgraph Storage["~/.knowledge-mcp/knowledge.sqlite (스키마 v3 · WAL · Unix 0600)"]
        DOCS["knowledge_docs\n(고정 rid, 후행 body_md)\nADR, 노트, 기술 레이더"]
        MEM["agent_memories\n(ULID + HLC + slot CAS + tombstone)\n결정, 함정, 체크포인트"]
        OPLOG["기기별 Op-Log 동기화\noplog-<device>.jsonl (git/Syncthing/폴더)"]
        MD["마크다운 백업\nnotes/*.md <-> [[wikilinks]]"]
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
    CLI <--> OPLOG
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
| `get_architecture_note` | `topic=""`, `limit=5`, `detail="standard"\|"compact"` | `kind='note'` 범위 개인 ADR/트러블슈팅 노트 하이브리드 검색 |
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
| **`multilingual-e5-small`** *(기본 내장)* | 118M (~123 MB, 384d) | 중상 (FTS5 보조 최적) | **매우 낮음** (`✓ 3.4 ms` 웜) | 일반 노트북 CPU · 100~5,000건 개인 지식 DB |
| **`EmbeddingGemma-300M`** *(향후)* | ~300M (~300 MB) | **상** (Matryoshka 768→384d) | 낮음~중간 | 경량 업그레이드 1순위 |
| **`Qwen3-Embedding-0.6B`** *(향후)* | ~600M (~600 MB, ~1.2 GB RAM) | **최상** (32K 컨텍스트) | 중간 (Apple Silicon 쾌적) | 대규모 한국어 문서 시맨틱 검색 |
| **`BGE-M3`** *(향후)* | 568M (~580 MB+) | 상 | 높음 | 복합 검색 파이프라인 |

```bash
KnowledgeMcp setup [--profile auto|fts5|e5-small] [--skip-model] [--force-model] [--no-plugin] [--dry-run] [--clients=...] [--ram-mb <MB>]
KnowledgeMcp doctor [--db <path>] [--json] [--fix] [--vacuum] [--ram-mb <MB>]
KnowledgeMcp serve [--db <path>]
KnowledgeMcp collect [--db <path>]
KnowledgeMcp import <file-or-dir> [--ocr] [--vision] [--vision-model <name>] [--include-images] [--md-only] [--prune] [--force] [--no-embed] [--db <path>]
KnowledgeMcp import-notes <file-or-dir> [--ocr] [--vision] [--vision-model <name>] [--include-images] [--md-only] [--prune] [--force] [--no-embed] [--db <path>]
KnowledgeMcp export-notes <out-dir> [--notes-only] [--db <path>]
KnowledgeMcp embed [--db <path>] [--reindex]
KnowledgeMcp eval [--json]
KnowledgeMcp sync --dir <sync-dir> [--dry-run] [--json] [--no-embed] [--db <path>]
KnowledgeMcp remember [--category <cat>] [--project <slug>] [--slot <slot>] [--ttl-days <N>] [--related-files <csv>] [--fact <text> | --stdin] [--batch-json] [--no-embed] [--db <path>]

# 전체 테스트 실행 (.NET + Python 플러그인)
dotnet test KnowledgeMcp.sln
python -m unittest discover -s plugins/solo-goal-harness/scripts -p "test_*.py" -v

# 로컬 성능 벤치마크 실행 (임시 합성 DB 사용)
dotnet run -c Release --project bench/KnowledgeMcp.Bench -- --docs 1000 --memories 500 --iterations 200 --repeat 3
```

**사전 빌드 지원 플랫폼:** Windows x64 (`win-x64`, `vec0.dll`) · macOS Apple Silicon (`osx-arm64`, `vec0.dylib`, ad-hoc 서명) · Linux x64 (`linux-x64`, `vec0.so`) · Linux ARM64 (`linux-arm64`, `vec0.so`).
</details>

<details>
<summary>변경 이력 (<code>v2.8.0</code> → <code>v1.0.0</code>) 및 포지셔닝 문서</summary>

- 제품 포지셔닝 SSOT: [`.agents/product-marketing.md`](.agents/product-marketing.md)
- 보안 정책 및 위협 모델: [`SECURITY.md`](SECURITY.md)

### [`v2.9.1`](https://github.com/tjdskaqks/knowledge-mcp/releases/tag/v2.9.1) — 만료 Tombstone 전파, Content-Hash Tombstone 매칭 & 소급 Backfill (`161/161` 테스트)
- **만료 소프트 툼스톤 통일 (`MemoryRepository.cs`, `ConsolidationService.cs`)**: `PruneExpiredCoreAsync`와 `consolidate`의 TTL 만료 처리를 하드 삭제 대신 소프트 툼스톤(`deleted_at`, `valid_to`, `superseded_by = 'expired:ttl'`, `slot_version + 1`, `hlc`)으로 통일해 Op-Log 동기화 시 만료가 양쪽 기기에 결정론적으로 전파됩니다.
- **Content-Hash Tombstone 매칭 & 소급 Backfill (`OpLogSyncService.cs`)**: 수신 `tombstone` op가 다른 `entityId`로 들어와도 `content_hash`로 매칭해 비활성화하며, 이미 하드 삭제된 과거 만료 항목도 `oplog-*.jsonl`에서 탐지해 소급 `tombstone` op를 발행함으로써 갈라진 기기의 활성 수와 `localStateHash`를 수렴시킵니다 (**161/161 자동화 테스트**: `.NET` 122 + `Python` 39).

### [`v2.9.0`](https://github.com/tjdskaqks/knowledge-mcp/releases/tag/v2.9.0) — `consolidate` CLI, `recall(as_of)`, 노트 Op-Log 통합, 선택적 AEAD 암호화, `export-mirror` & `doctor --sync` (`160/160` 테스트)
- **오프라인 정비 (`KnowledgeMcp consolidate [--dry-run] [--json]`)**: 만료 TTL 메모리 무손실 아카이브(`superseded_by = 'expired:ttl'`), 깨진 `related_files` 탐지, 고아 벡터 정리, 중복 content-hash 그룹 리포트를 기본 결정론적 패스로 제공하며, 실행 전 온라인 SQLite 스냅샷을 자동 생성합니다.
- **시점 질의 (`recall(..., as_of?)`)**: MCP 도구 수(9개 고정)를 늘리지 않고 `valid_from`/`valid_to`/`deleted_at` 기준으로 특정 ISO-8601 시점에 유효했던 기억을 조회합니다.
- **노트 Op-Log 통합 + 선택적 AEAD 암호화 + `doctor --sync`**: 노트(`kind='note'`)도 메모리와 동일한 기기별 `oplog-<device>.jsonl`로 통합 동기화(content-hash dedupe 포함)하며, `--passphrase`/`--passphrase-env`로 `.NET` 표준 `AesGcm`(`ENC1:`) 암호화(기본 OFF)를 지원합니다. `doctor --sync <dir>`로 기기 간 상태 해시 및 어긋남을 조기 탐지합니다.
- **읽기 전용 마크다운 미러 (`export-mirror`) & 파생 엔터티 인덱스**: `export-mirror`는 `READ_ONLY_MIRROR.md` 센티넬을 생성하며 `DocumentImporter`가 미러 역수입을 명시 거부합니다(SQLite 단일 원본 보장). 파생 `entity_mentions` 인덱스는 재구축 가능하며, `multilingual-e5-small`이 이미 `Recall@5 100.0%` / `MRR 1.000` (`3.4 ms` 웜 중앙값)을 달성하므로 엔터티 검색 부스트는 기본 OFF(`KNOWLEDGE_MCP_ENTITY_BOOST=1`)로 유지합니다 (**160/160 자동화 테스트**: `.NET` 121 + `Python` 39).

### [`v2.8.1`](https://github.com/tjdskaqks/knowledge-mcp/releases/tag/v2.8.1) — Op-Log Content-Hash Dedupe & Superseded 이력 가드 (`153/153` 테스트)
- 구 export/import로 기기별 `entityId`가 갈라진 메모리를 `content_hash`로 재매핑하는 dedupe(`sync --dry-run --json`의 `deduped` 집계)와 superseded 이력 op의 활성 부활 차단 가드를 추가했습니다.

### [`v2.8.0`](https://github.com/tjdskaqks/knowledge-mcp/releases/tag/v2.8.0) — 평가 하네스(`eval`), 스키마 v3(ULID+HLC+Tombstone), Op-Log 파일 동기화(`sync --dir`), 500자 초과 무손실 분리 (`151/151` 테스트)
> *설계 근거: 2026-12-30 AI 회의(Muse·Gemini·Claude·웹 리서치 172건) 합의안을 반영해 단일 바이너리·9도구 고정·제로 텔레메트리 정체성을 유지하면서 다기기 동기화 무결성과 평가 게이트를 확립했습니다.*
- **평가 하네스 (`KnowledgeMcp eval [--json]`)**: 한/영 골든 쿼리 기반 `Recall@k`·`MRR`, 중복/모순 fixture, `<= 2,048 B` 배너 토큰 예산을 오프라인 측정해 임계값·모델 변경 전 검증 게이트를 제공합니다.
- **스키마 v3 무결성 코어 (`KnowledgeDb.cs`, `UlidGenerator.cs`, `HybridLogicalClock.cs`)**: 자동 `.pre-schema-v3.bak` 백업과 함께 단조 ULID, HLC(`ts:counter:device`), `slot_version` CAS, `valid_from`/`valid_to`, tombstone(`deleted_at`), `sync_scope`(`shared`|`local_only`), `reuse_count`, `pinned`, `embedding_model` 태그, `sync_conflicts` 격리 테이블을 추가했습니다. `export-notes` 프론트매터에 `kind: note`를 명시하고 `import-notes`가 `kind: agent_memories` 파일과 Workspace Jail 이탈 경로를 자동 차단합니다.
- **기기별 Append-Only Op-Log 동기화 (`KnowledgeMcp sync --dir <path> [--dry-run]`)**: 각 기기가 자기 `oplog-<device>.jsonl`에만 append하고 FTS5/임베딩을 제외한 변경분을 멱등 replay합니다. 병합 전 온라인 SQLite 스냅샷 자동 생성, `--dry-run` 리포트, HLC+`slot_version`+`parent_hash` 분기 충돌 격리, tombstone 전파, 수신 op 보안 가드 재적용을 지원합니다.
- **500자 초과 무손실 분리 & 가드레일**: `remember` 입력이 500자를 초과하면 LLM 없이 결정론적으로 `<=500자` 요약 + 자동 연결 상세 문서(`detail_doc_id`)로 무손실 분리해 `wasSplit`/`detailDocId`를 반환하며, 설정 가능 임계값(`KNOWLEDGE_MCP_SIMILAR_THRESHOLD`) 기반 `similarIds` 경고 + `reuse_count` 증가 및 `goal_guard.py` 우선순위 배너 패커(`pinned`→활성 슬롯→최근성→`reuse_count`)를 적용했습니다 (**151/151 자동화 테스트**: `.NET` 112 + `Python` 39).

### [`v2.7.0`](https://github.com/tjdskaqks/knowledge-mcp/releases/tag/v2.7.0) — 로컬 멀티모달 문서 인덱싱 & 제로-LLM OS OCR (PDF · 스캔 PDF · Excel `.xlsx` · CSV/TSV · Word · PPT · SVG · 이미지, `146/146` 테스트)
- **마크다운 정규화 멀티모달 인제션 (`src/KnowledgeMcp/Ingestion/`, 툴 9개·스키마 v2 유지)**: `KnowledgeMcp import <파일-또는-폴더>`(기존 `import-notes` 완전 호환)로 `.md`·`.txt`·`.pdf`(`PdfPig` Apache-2.0, `CVE-2026-135173` 패치 포함 + 스캔 PDF 내장 이미지 자동 OS OCR)·`.xlsx`(순수 BCL OOXML, 날짜 직렬값·희소 열·다중 시트)·`.csv`/`.tsv`(RFC 4180)·`.docx`·`.pptx`(숫자 정렬 슬라이드+발표자 노트)·`.svg`·래스터 이미지를 구조화 마크다운으로 인덱싱합니다.
- **온디바이스 LLM 없어도 동작하는 3-OS 제로-LLM OCR (`LocalOcrEngine.cs`)**: `--ocr`(또는 Ollama 미설치 시 `--vision`/단일 이미지 자동 폴백)으로 Windows 내장 `Windows.Media.Ocr`(~0.5초)·macOS 내장 Apple Vision(`osascript` JXA)·Linux `tesseract` CLI를 `₩0` 오프라인 실행하고 `doctor`에 `Local OCR : READY` 상태를 표시합니다.
- **보안·성능 가드**: XXE(`DtdProcessing.Prohibit`, `XmlResolver=null`), 실제 읽기 바이트 기반 ZIP-폭탄 차단, OOXML 관계 경로 탈출 차단, MCP LFI 방지를 위한 CLI 전용 파일 읽기, 환경변수(`KMCP_OCR_IMAGE`)/`ArgumentList` 명령 인젝션 방지, 비루프백 `OLLAMA_HOST` Fail-Closed, Vision/OCR 출력 12종 시크릿 마스킹 + 프롬프트 인젝션 라인 무력화, `source_url`+`published_at` 기반 O(1) 사전 스킵, ID 충돌 방지(`note:spec`, `note:spec-pdf`, `note:spec-xlsx`) (**146/146 자동화 테스트**: `.NET` 107 + `Python` 39).

### [`v2.6.0`](https://github.com/tjdskaqks/knowledge-mcp/releases/tag/v2.6.0) — 9개 MCP 툴 전수 감사·중복 제거, 테이블 분리 캐시/SIMD, Qwen 3.5 온디바이스 요약 (`132/132` 테스트)
- **온디바이스 LLM 요약 업그레이드 (`HardwareProbe.cs`, `goal_guard.py`)**: 2026 경량 모델 우선순위(`qwen3.5:4b` → `qwen3.5:2b` → `qwen2.5:3b` 등) 적용, 임베딩 전용 모델(`nomic-embed-text`, `bge-m3`, `qwen3-embedding`) 자동 제외, `ollama run --think=false` 자동 전달 + `<think>...</think>` 사전 스트립, Windows `%LOCALAPPDATA%\Programs\Ollama\ollama.exe` 폴백 및 Windows `cp949` UTF-8 `stdin` 깨짐 수정(`Program.cs` `StreamReader(UTF-8)` + `ensure_ascii=True`), `config --set` 다중 지정(`action="extend"`) 수정. `i7-1360P` 노트북 CPU 실측 **웜 `9.8초` / 콜드 `21.2초`**.
- **성능 최적화 & 코드 중복 제거**: `doc_write_gen` / `mem_write_gen` 테이블별 분리(`remember()` 호출 시 문서 캐시·문서 SIMD 벡터 스냅샷 유지), `get_project_context` 4개 순차 쿼리를 단일 **`UNION ALL`** SQL로 통합(p50 `0.328 ms`), `ReadCache` TTL 우선 + 최하위 25% 표적 축출 및 stale-generation 덮어쓰기 방지, `ContentSecurityGuard` `SearchValues<string>` SIMD 고속 경로, `get_item(ids)` 배치 `GetBacklinksBatchAsync`(N+1 제거), `SearchMultiQueryAsync`/`RecallMultiQueryAsync` `Task.WhenAll` 병렬화 및 `RankFusion.FuseMany`/`MergeUnique` 통합, `LocalOnnxEmbeddingProvider` lock-free `Volatile` 수정 및 `PersistentQueryVectorCache` 32회당 1회 축출 스로틀.
- **9개 MCP 툴·보안 엣지케이스 전수 수정**: `get_item` 범위 초과 `from_line` 본문 32 KB 유출 및 `int.MaxValue` 오버플로 수정, CommonMark `## C#`/`## F#` 헤딩·스니펫 매칭 수정, `add_note` `tags` 시크릿/BiDi 검사 추가, `FindVectorNeighborsAsync` `SimilarExisting` 읽기 보안 정화 및 만료 필터 추가, 빈 쿼리 `recall(project, category)`/`around_id="auto"` 허용, 타임존 포함 `date_start`/`date_end` UTC 정규화, `RememberCliService` `Merged`/`Superseded` 카운터 수정, `goal_guard.py` `apply_patch` 추가 라인(`+`) 전용 스캔·프로젝트 스코프 `fileContextHint`·`global` `preference` 보강·`run-py.cmd` Windows Store 스텁 우회 (**132/132 자동화 테스트**: `.NET` 93 + `Python` 39).

### `v2.5.0` — 세션 시작/압축 직후 가시적 기억 복원 & 옵트인 온디바이스 LLM 자동 요약
- 일반 대화·`/goal` 세션 모두에서 `SessionStart`·`PreCompact`·Gemini `PreCompress`→`BeforeAgent`가 `knowledge.sqlite`를 읽기 전용 조회해 `<knowledge_session_context>` 주입 및 3~5줄 `systemMessage` 배너 출력; 옵트인 루프백 전용 `ollama` CLI 백그라운드 요약 워커 및 `KnowledgeMcp remember --batch-json --stdin` CLI 추가.

### `v2.4.0` — 100배+ 로컬 검색 가속 (Dual-FTS5 + 인메모리 SIMD + Zero-Copy ONNX + 사이드카 `qcache`)
- 스키마 v2(`docs_fts_trigram`, `doc_links`, `kv_meta`), `TensorPrimitives.Dot` 인메모리 SIMD 벡터 검색, Zero-Copy `OrtValue` ONNX 추론, 사이드카 `knowledge.qcache.sqlite`, `queries[]`·배치 `get_item(ids)`·`backlinks`·`knowledge://stats` 리소스 추가.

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
