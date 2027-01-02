# KnowledgeMcp

**English** | [한국어](README.ko.md)

[![Latest Release](https://img.shields.io/github/v/release/tjdskaqks/knowledge-mcp?display_name=tag&color=512BD4)](https://github.com/tjdskaqks/knowledge-mcp/releases/latest)
[![CI](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![MCP Tools](https://img.shields.io/badge/MCP%20Tools-9%20(Zero%20Bloat)-10B981)](#mcp-tools-9-tools--3-prompts--3-resources)
[![Zero Telemetry](https://img.shields.io/badge/Telemetry-0%20(CI%20Enforced)-0EA5E9)](SECURITY.md)

### Share local memory across Claude Code, Codex CLI, Gemini CLI & Antigravity — at `$0/mo`, with CI-enforced zero telemetry.

Stop re-explaining your architecture every time you compact a session or switch coding agents. `KnowledgeMcp v2.9.1` puts hybrid semantic + keyword search (**SQLite WAL + Dual-FTS5 (`unicode61` + `trigram`) + table-isolated in-memory SIMD `TensorPrimitives.Dot` + `sqlite-vec` + zero-copy local CPU ONNX**), **cross-device append-only Op-Log sync (`sync --dir`, unified memories + notes, optional AEAD encryption)**, **`consolidate` maintenance & `recall(as_of)` point-in-time queries**, **visible session-start/compaction memory restore**, an **opt-in on-device LLM (`qwen3.5:4b --think=false`) auto-summarizer**, and a **4-agent autonomous `/goal` safety harness** into a single `.NET 11` binary — with zero Docker containers, zero cloud API fees, **`0.004 ms` (`4 µs`)** cached lookups, and **`0.273 ms`** uncached session briefings (`v2.9.0` benchmark).

**[Install in 30s](#30-second-install)** · **[Download Latest Release](https://github.com/tjdskaqks/knowledge-mcp/releases/latest)** · **[On-Device Auto-Summarizer](#on-device-llm-auto-summarizer-model-guide-0)** · **[Why KnowledgeMcp](#why-knowledgemcp)** · **[Benchmarks](#measured-performance-v290)** · **[Security Model](SECURITY.md)**

---

## 30-Second Install

One command downloads the prebuilt binary for your OS, SHA-256 verifies the local multilingual ONNX model (~123 MB), backs up existing configs (`.bak`) before merging detected MCP clients, and runs `doctor`:

### macOS (Apple Silicon) & Linux (`x64` / `arm64`)
```bash
curl -fsSL https://raw.githubusercontent.com/tjdskaqks/knowledge-mcp/master/scripts/install.sh | bash
```

### Windows (PowerShell)
```powershell
irm https://raw.githubusercontent.com/tjdskaqks/knowledge-mcp/master/scripts/install.ps1 | iex
```

> **Zero Risk:** 100% local SQLite file (`~/.knowledge-mcp/knowledge.sqlite`), SHA-256 verified weights, automatic `.bak` backups before touching any client config, reversible anytime via `export-notes` Markdown export, and CI-verified zero telemetry during `serve`.

<details>
<summary>Optional install & diagnostic flags (dry-run, low-RAM auto-profile, JSON doctor)</summary>

```bash
# Preview client config changes without modifying any file
~/.knowledge-mcp/KnowledgeMcp setup --dry-run

# Auto-pick FTS5-only (~25 MB RAM) vs multilingual-e5-small based on host RAM/disk
~/.knowledge-mcp/KnowledgeMcp setup --profile=auto

# Skip the 123 MB ONNX model completely (ultra-lightweight FTS5-only mode)
~/.knowledge-mcp/KnowledgeMcp setup --skip-model

# Configure specific clients only (antigravity, claude, codex, gemini)
~/.knowledge-mcp/KnowledgeMcp setup --clients=claude,codex

# Inspect DB, CPU SIMD/RAM, Embedding Fit Matrix, cold/warm ONNX latency, WAL/orphan vectors, and Skill Hygiene
~/.knowledge-mcp/KnowledgeMcp doctor
~/.knowledge-mcp/KnowledgeMcp doctor --json
~/.knowledge-mcp/KnowledgeMcp doctor --fix --vacuum

# Incremental multimodal docs import (works WITHOUT an on-device LLM: PDF, scanned PDF, Excel .xlsx, CSV/TSV, Word, PPT, SVG & OS OCR images)
~/.knowledge-mcp/KnowledgeMcp import ./docs --prune
~/.knowledge-mcp/KnowledgeMcp import ./docs --ocr      # Zero-LLM built-in OS OCR (Windows.Media.Ocr / Apple Vision / Tesseract, ~0.5s)
~/.knowledge-mcp/KnowledgeMcp import ./docs --vision   # Local Ollama (qwen3.5:4b) vision summary+OCR (auto-falls back to OS OCR if Ollama absent)
~/.knowledge-mcp/KnowledgeMcp import ./pricing.xlsx    # Index a single file directly

# Cross-device append-only Op-Log sync (transport-agnostic: git, Syncthing, or shared folder)
~/.knowledge-mcp/KnowledgeMcp sync --dir ./sync-dir --dry-run
~/.knowledge-mcp/KnowledgeMcp sync --dir ./sync-dir --json

# Offline retrieval & guardrail evaluation harness (golden set: 4 docs, 4 memories, 8 EN/KO queries)
~/.knowledge-mcp/KnowledgeMcp eval
~/.knowledge-mcp/KnowledgeMcp eval --json
```
</details>

---

## What You Get in Practice

- **1. Visible SessionStart/Compaction Memory Restore + 3-Layer Progressive Disclosure (`Index` -> `Timeline` -> `Batch/Query Excerpt`)**
  - **Instant Session Restore (`0-LLM`, `<= 2,048 B`):** Works in both regular and `/goal` sessions. `SessionStart`, `PreCompact`, and Gemini `PreCompress` -> `BeforeAgent` read `knowledge.sqlite` read-only, inject `<knowledge_session_context>`, and surface a compact 3–5 line banner in Claude Code & Gemini CLI:
    ```text
    [KnowledgeMcp · knowledge-mcp] compact restored: 1 checkpoint · 3 decisions/gotchas · 1 global pref
      • [checkpoint] Completed v2.6.0 9-tool audit and dual write_gen split; next: verify 3-OS CI
      • [decision] On-device auto-summarizer runs qwen3.5:4b --think=false (3.3 GB) locally
      • [gotcha] Force UTF-8 StreamReader on stdin to prevent Windows cp949 JSON corruption
    ```
  - **3-Layer Retrieval (Fixed 9 Tools):** Parallel `queries[]` RRF fusion (up to 5 queries) -> `recall(around_id="mem:..." | "auto")` 1-hop chronological timeline -> batch `get_item(ids, section | from_line | query)` smart excerpts (>80% token reduction on 10 KB+ docs) + batched `backlinks` + static `knowledge://stats` resource.
- **2. Cross-Device Op-Log Sync, Schema v3 Integrity Core & Offline Eval Harness (`v2.8.0`)**
  - **Per-Device Append-Only Op-Log Sync (`sync --dir [--dry-run] [--json]`):** Each device appends only to its own `oplog-<device>.jsonl` file so concurrent writes never collide on the same file. Transport is up to you (git, Syncthing, or any shared folder). Every sync creates an automatic pre-sync online SQLite snapshot, isolates concurrent branch conflicts in `sync_conflicts`, re-applies `ContentSecurityGuard` to every incoming op, and excludes FTS5/embeddings (rebuilt locally per device). Use `export-notes` for Markdown backup/portability.
  - **Schema v3 Integrity Core:** Monotonic ULIDs + Hybrid Logical Clock (`HLC`) + `slot_version` CAS + tombstones (`deleted_at`); stale writes are rejected and recorded only as `supersededBy` history.
  - **Zero Silent Loss & Guardrails:** `remember` keeps summaries `<= 500 chars` and deterministically splits longer inputs (zero LLM) into an auto-linked detail note (`wasSplit`, `detailDocId`); returns configurable `similarIds` warnings (`KNOWLEDGE_MCP_SIMILAR_THRESHOLD`) without blocking writes; packs session banners by priority (`pinned` -> active slot -> recency -> `reuse_count`) within `<= 2,048 B`.
  - **Offline Evaluation Harness (`eval [--json]`):** Built-in golden set (**4 golden docs + 4 seeded memories, 8 bilingual EN/KO queries**, in-memory SQLite Dual-FTS5 path) measures **`Recall@5 100.0%`**, **`MRR 1.000`**, duplicate/contradiction guards, and **`440 B` (~147 tok)** banner size before any threshold or model change.
- **3. Table-Isolated Microsecond (`4 µs`) Cache + Single `UNION ALL` Context + In-Memory SIMD**
  - Dedicated `doc_write_gen` and `mem_write_gen` counters keep `knowledge_docs` `ReadCache` entries and document SIMD vector snapshots warm even while calling `remember()`. `get_project_context` fuses 4 sequential queries into a single `UNION ALL` SQL query (**`0.328 ms`** uncached / **`0.006 ms`** cached).
  - Pure `.NET 11` `HardwareProbe` detects CPU cores, SIMD (`AVX-VNNI`/`AVX2`/`NEON`), OS RAM, and local `ollama` CLI to auto-tune zero-copy `OrtValue` ONNX threads (`✓ 3.4 ms` warm CPU median) and report both Embedding Fit and Local LLM readiness in `doctor`.
- **4. Security-First Privacy & Defense-in-Depth ([`SECURITY.md`](SECURITY.md))**
  - **CI-Enforced Zero Telemetry:** `SecurityEnforcementTests.cs` statically scans `src/KnowledgeMcp/` and `goal_guard.py` on every push across Linux, macOS, and Windows to guarantee **0** outbound calls during `serve` and **0** network imports in `goal_guard.py`.
  - **SIMD `<private>` Redaction & Fail-Closed Tag Stripping:** `SearchValues<string>` fast-path strips `<private>`, `<solo_goal_state>`, `<knowledge_session_context>`, `<claude-mem-context>`, `<persisted-output>`, and `<system-reminder>` (all fail-closed if unclosed) before embedding or indexing.
  - **12-Class Secret & Prompt-Injection Guard:** Validates `fact`, `title`, `body_md`, and `tags` against 12 secret classes (never echoing values), BiDi spoofing (including `\u200E`/`\u200F`/`\u2060`), and prompt injections; neutralizes tampered rows and `SimilarExisting` neighbors at read time; enforces `0600` DB permissions on Linux/macOS.
- **5. Proof-Driven 4-Agent Autonomous `/goal` Harness + Opt-In On-Device LLM Auto-Summarizer (`$0`)**
  - Bundled `plugins/solo-goal-harness` runs across **Antigravity**, **Claude Code**, **Gemini CLI**, and **Codex CLI**: blocks destructive commands, 12 secret leaks (scanning only added `+` lines in `apply_patch`), shell test-bypass flags (`--no-verify`, `-DskipTests`), and untrusted-repo `verifyCommand` payloads, plus project-scoped `PreToolUse(Read)` gotcha hints (`<= 300 B`).
- **6. Local Multimodal Document Ingestion (introduced in `v2.7.0` — Works With OR Without an On-Device LLM)**
  - Run `KnowledgeMcp import <file-or-dir>` to index `.md`, `.txt`, `.pdf` (including automatic scanned-PDF OCR), `.xlsx`, `.csv`/`.tsv`, `.docx`, `.pptx`, `.svg`, and images (`.png`/`.jpg`/`.webp`/`.gif`/`.bmp`) into structured Markdown (`## Page N`, `## Sheet: <name>`, `## Slide N`, `## Extracted Text`).
  - **Zero On-Device LLM Required:** All text/office/PDF parsing is pure code, and images/scanned PDFs use **`--ocr`** (or automatic fallback when `--vision` finds no Ollama) powered by **built-in OS OCR** — **Windows `Windows.Media.Ocr` (~0.5s)**, **macOS Apple Vision (`osascript`)**, or **Linux `tesseract` CLI** at `$0`. When Ollama (`qwen3.5:4b`) is installed, `--vision` adds semantic diagram/UI summaries.
  - **Still 9 MCP tools, Schema v3, zero binary BLOBs in SQLite:** immediately searchable via `search_tech_radar` and sliceable via `get_item(section="Sheet: Pricing" | "Page 2", query="...")` (>80% token reduction), hardened against XXE, ZIP bombs, path traversal, secrets, and prompt-injected screenshots.

---

## Local Multimodal Document Support Matrix (introduced in `v2.7.0`)

| Format | Extractor (Needs On-Device LLM?) | Extra Dependency | Structured Output (`get_item(section)` Ready) | Security & Performance Guards |
| :--- | :--- | :---: | :--- | :--- |
| **Markdown / Text** (`.md`, `.txt`) | Native UTF-8 (**No LLM**) | 0 (BCL) | Native headings, frontmatter & `[[wikilinks]]` | `<private>` + 12 secrets + BiDi strip |
| **Excel** (`.xlsx`) | Pure BCL OOXML ZIP+XML (**No LLM**) | 0 (BCL) | `## Sheet: <name>` + Markdown tables (dates & sparse cols) | XXE prohibited · ZIP-bomb byte caps · sheet/row limits |
| **CSV / TSV** (`.csv`, `.tsv`) | RFC 4180 parser (**No LLM**) | 0 (BCL) | `## Table Data` + Markdown table | Quoted commas/newlines/pipe escaping · 500-row cap |
| **Word / PPT** (`.docx`, `.pptx`) | Pure BCL OOXML ZIP+XML (**No LLM**) | 0 (BCL) | Headings/tables/lists · `## Slide N` + `### Speaker Notes` | XXE prohibited · ZIP-bomb & path-traversal guards |
| **PDF / Scanned PDF** (`.pdf`) | `PdfPig` + automatic scanned-page OS OCR (**No LLM**) | 1 pure-managed pkg | `## Page N` (reading-order text, up to 20 scanned pages auto-OCR) | No AcroForm calls · 200p/50 MB/480 KB caps · safe encrypted skip |
| **SVG** (`.svg`) | Pure BCL `XmlReader` (**No LLM**) | 0 (BCL) | `## SVG Metadata` · `## SVG Text Content` | `DtdProcessing.Prohibit` XXE guard |
| **Raster Images** (`.png`/`.jpg`/`.webp`/`.gif`/`.bmp`) | `--ocr` built-in OS OCR (WinRT/Apple Vision/Tesseract, **No LLM**, ~0.5s) · optional `--vision` (local Ollama, auto-falls back to OS OCR) | 0 (OS built-in/CLI) | `## Image Metadata` + `## Extracted Text` / `## Visual Analysis` | Env-var/`ArgumentList` zero-injection · non-loopback `OLLAMA_HOST` fail-closed · OCR secret & injection neutralization · O(1) pre-skip |

---

## On-Device LLM Auto-Summarizer Model Guide (`$0`)

By default (`localSummarizer=off`), `KnowledgeMcp` makes **zero LLM calls**. Enable `localSummarizer=ollama` to get `claude-mem`-style background session summarization on `PreCompact` and `SessionEnd` at **`$0` cloud cost** — strictly loopback-only (`OLLAMA_HOST` fail-closed), zero network imports in Python, and `<private>` + 12-class secret redaction before prompting.

| Local Model | Disk Size | Recommended Host | Multilingual + JSON Quality | Measured on 16T Laptop CPU (`i7-1360P`, 32 GB) | Fit Verdict |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **`qwen3.5:4b`** *(`--think=false`)* | **3.3 GB** | **16–32 GB RAM** (no dGPU needed) | **Best** (256K ctx, top code/CJK JSON) | **`9.8s` warm / `21.2s` cold** (`✓ measured`) | **Default Pick** |
| **`qwen3.5:2b`** *(`--think=false`)* | 1.9 GB | 8–16 GB RAM | High | ~5–8s (est.) | Lightweight Pick |
| **`qwen2.5:3b`** | 1.9 GB | 8–16 GB RAM | Solid (non-thinking, stable JSON) | ~6–9s (est.) | Stable Fallback |
| `gemma4:e2b` | 4.6–7.2 GB | 16–32 GB RAM | Good (multimodal weight overhead) | Slower (vision/audio overhead) | Text-only overkill |
| `qwen4:35b-a3b` | ~36–37 GB | **64 GB+ RAM / discrete GPU** | Frontier local | Exceeds 32 GB RAM (swaps) | Workstation only |

> **Why `--think=false` matters:** Qwen 3.5 enables `<think>` reasoning by default, which burns 50–80s on laptop CPUs. `solo-goal-harness v2.6` automatically passes `ollama run --think=false`, strips any stray `<think>...</think>` blocks before JSON extraction, and ignores embedding-only models (`nomic-embed-text`, `bge-m3`, `qwen3-embedding`).
> **RAM tip:** Ollama automatically unloads `qwen3.5:4b` (~3.3 GB) after its default 5-minute idle `keep_alive` window, or you can free RAM immediately anytime with `ollama stop qwen3.5:4b`.

```bash
# 1) Pull a lightweight local model (recommended for 16–32 GB RAM)
ollama pull qwen3.5:4b

# 2) Enable opt-in local summarizer & verify in doctor
python ~/.gemini/config/plugins/solo-goal-harness/scripts/goal_guard.py config --set localSummarizer=ollama --set localLlmModel=qwen3.5:4b
~/.knowledge-mcp/KnowledgeMcp doctor
```

---

## Why KnowledgeMcp?

`KnowledgeMcp` combines the highest-leverage ideas from `claude-mem`, `context-mode`, `OpenMemory`, `Basic Memory`, `llmfit`, `ponytail`, and `hermes-agent` into one MIT-licensed binary without extra LLM bills or runtime sprawl:

| Capability | **KnowledgeMcp** | `claude-mem` | `context-mode` | `OpenMemory` / `Mem0` | `Basic Memory` |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **Runtime footprint** | **1 binary (`.NET 11`) + 1 SQLite file** | Node + SQLite + Chroma | Node 24 + SQLite + Git Bash | Python + Docker + Vector DB | Python + SQLite + MD |
| **Extra LLM cost for memory** | **`$0` (0 by default · opt-in local `qwen3.5:4b` $0)** | Cloud background LLM calls | `$0` | Per-turn LLM extraction | `$0` |
| **Cross-agent shared memory** | **Claude · Codex · Gemini · Antigravity** | Claude-centric | Per-project hooks | API-centric | MCP clients |
| **Hybrid search (FTS5 + local ONNX)** | **Yes (Dual-FTS5 + SIMD + `sqlite-vec` + E5)** | Yes (Chroma) | FTS5 only (no vectors) | Vector-heavy | FTS + graph |
| **3-Layer disclosure (`index` -> `timeline` -> `query` excerpt)** | **Yes (`queries[]`, `around_id="auto"`, batch `get_item(ids, query)`, `backlinks`, `knowledge://stats`)** | Yes (`search`/`timeline`/`get`) | Smart snippets (`ctx_search`) | Full facts | Markdown files |
| **Privacy & security guarantees** | **CI zero-telemetry · `<private>` · 12 secrets · BiDi/injection · `0600` DB** | `<private>` tags | CI zero-telemetry · proxy surface | Cloud/API dependent | Local files |
| **Code staleness & bitemporal history** | **`related_files` -> `isStale` · `validTo`/`supersededBy`** | Session timeline | Session events | Versioning | Manual notes |
| **Cross-device sync** | **Op-Log file sync (`sync --dir`, 0 servers)** | — | — | — | — |
| **Deterministic 4-agent `/goal` hooks** | **Bundled `solo-goal-harness` (0 deps)** | Capture hooks | Proxy/compaction hooks | — | — |
| **License** | **MIT** | AGPL-3.0 | ELv2 (source-available) | Apache-2.0 | AGPL-3.0 |

---

## Measured Performance (`v2.9.0`)

Measured on `v2.9.0` with [`bench/KnowledgeMcp.Bench`](bench/KnowledgeMcp.Bench) (`--docs 1000 --memories 500 --iterations 200 --repeat 3`, real `multilingual-e5-small` ONNX + `sqlite-vec`, Windows 11 x64 `i7-1360P` 16T CPU, 32 GB RAM) and [`scripts/bench_v29.ps1`](scripts/bench_v29.ps1) (`-Repeats 5`, cold CLI process median):

| Workload (p50 median) | `v2.0.0` Baseline | `v2.9.0` (Uncached) | `v2.9.0` (`ReadCache`) | Speedup / Notes |
| :--- | :---: | :---: | :---: | :--- |
| Repeated hybrid search (`search_tech_radar`) | `12.042 ms` | `2.459 ms` (`4.9x`) | **`0.004 ms`** (`4 µs`) | **3,010x** |
| Shared memory recall (`recall`) | `6.142 ms` | **`0.907 ms`** (`6.8x`) | **`0.004 ms`** (`4 µs`) | **1,535x** |
| Recent items listing (`get_recent`) | `2.338 ms` | **`0.039 ms`** (`59.9x`) | **`0.003 ms`** (`3 µs`) | **779x** |
| Session briefing (`get_project_context`, 1 `UNION ALL`) | `0.440 ms` | **`0.273 ms`** | **`0.006 ms`** (`6 µs`) | **73x** |
| Warm hybrid search (50 distinct queries) | `25.008 ms` | **`2.117 ms`** | — | **11.8x** |
| Short 2-char CJK/code query (`AI`, `C#`, `검색`) | `9.092 ms` | **`1.361 ms`** | — | **6.7x** |
| 30 KB item fetch (`get_item`) | — | **`0.103 ms`** | — | Sub-millisecond |
| ONNX query embedding (`multilingual-e5-small`) | — | **`3.436 ms`** (p95 `4.390 ms`) | — | `working_set` **`319.0 MB` RSS** |
| SQLite connection open (`open_connection`) | `21.5 µs` (`v2.1`) | **`0.2 µs`** p50 | — | **107x** (vs `v2.1`) |
| Cold first hybrid search (`cold_first_search`) | `~1,256 ms` (`v2.1`) | **`753.10 ms`** | — | **1.7x** (+20 ms vs `v2.6.0` from Schema v3 init) |
| **v2.9.0 CLI:** `sync --dry-run --no-embed` (166 ops + dedupe) | — | **`424.54 ms`** | — | **`391.0 ops/sec`** (cold CLI process) |
| **v2.9.0 CLI:** `consolidate --dry-run` (1,338 docs, 50 mems) | — | **`248.24 ms`** | — | Cold CLI process median |
| **v2.9.0 CLI:** `eval` (8 bilingual queries + 440 B banner) | — | **`377.38 ms`** | — | In-memory SQLite, `Recall@5 100.0%` |
| **v2.9.0 CLI:** `doctor --sync` (live DB + 166-op dir) | — | **`383.80 ms`** | — | State hash + dry-run drift check |
| On-device auto-summarizer (`qwen3.5:4b --think=false`) | — | **`9.8 s` warm** (`21.2 s` cold) | — | **`$0` cloud cost** (`v2.6.0` measured on `i7-1360P`) |

> **Changes vs `v2.6.0`:** Warm hybrid search (`2.510 -> 2.117 ms`), `recall` (`1.131 -> 0.907 ms`), and `get_project_context` (`0.328 -> 0.273 ms`) improved slightly under identical conditions; `cold_first_search` (`732.44 -> 753.10 ms`) increased by ~20 ms due to Schema v3 metadata initialization. 779x–3,010x speedups apply to repeated reads served from cross-process `PRAGMA data_version` + table-scoped `doc_write_gen`/`mem_write_gen` `ReadCache` (`0.003–0.006 ms`).

<details>
<summary>Live <code>KnowledgeMcp doctor</code> output (<code>v2.8.0</code> · Schema v3 · hardware probe · <code>Local LLM</code> / <code>Local OCR</code> · Embedding Fit Matrix & Skill Hygiene)</summary>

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

## Architecture

```mermaid
flowchart LR
    subgraph Clients["Multi-Agent MCP Clients (Concurrent STDIO)"]
        AG[Antigravity]
        CC[Claude Code]
        CX[Codex CLI]
        GC[Gemini CLI]
    end

    subgraph Engine["KnowledgeMcp v2.9.1 (Single .NET 11 Binary · 0 Telemetry)"]
        MCP["9 MCP Tools + 3 Prompts\n+ 2 Templates + knowledge://stats"]
        SEC["ContentSecurityGuard (SIMD)\n<private> · Fail-Closed Tags · 12 Secrets · BiDi"]
        CACHE["4µs Table-Isolated ReadCache\n(PRAGMA data_version + doc/mem_write_gen)"]
        RRF["Dual-FTS5 + SIMD Vector RRF\n+ Single UNION ALL get_project_context"]
        ONNX["Zero-Copy OrtValue ONNX (3.4ms)\n+ Sidecar qcache + Opt-In Ollama qwen3.5:4b"]
        CLI["CLI: setup · doctor · sync --dir · eval\ncollect · remember --batch-json · import/export"]
    end

    subgraph Storage["~/.knowledge-mcp/knowledge.sqlite (Schema v3 · WAL · 0600 on Unix)"]
        DOCS["knowledge_docs\n(stable rid, trailing body_md)\nADRs, Notes, Tech Radar"]
        MEM["agent_memories\n(ULID + HLC + slot CAS + tombstone)\nDecisions, Gotchas, Checkpoints"]
        OPLOG["Per-Device Op-Log Sync\noplog-<device>.jsonl (git/Syncthing/folder)"]
        MD["Markdown Backup\nnotes/*.md <-> [[wikilinks]]"]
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

**Physical Table Isolation:** `knowledge_docs` (curated ADRs, notes, tech radar) and `agent_memories` (working memory, preferences, checkpoints) use separate FTS5 and `vec0` tables so ephemeral session notes never pollute technical reference search.

---

## Bundled 4-Agent `/goal` Harness (`plugins/solo-goal-harness`)

Included in the repo and every release archive, [`plugins/solo-goal-harness`](plugins/solo-goal-harness/README.md) runs deterministic Python stdlib hooks across **Antigravity**, **Claude Code**, **Gemini CLI**, and **Codex CLI**:

- **SessionStart & Post-Compaction Visible Memory Restore (`<= 2,048 B`, clock-free, 0-LLM):** Works in **both regular and `/goal` sessions**. `SessionStart` + `PreCompact` + Gemini `PreCompress` -> `BeforeAgent` read active project memories from `knowledge.sqlite` (`?mode=ro`), inject `<knowledge_session_context>` (+ `<solo_goal_state>` when `/goal` is active), and surface a compact 3–5 line user-visible `systemMessage` banner in Claude Code & Gemini CLI (0 tokens when idle, skips `resume`).
- **Opt-In On-Device LLM Auto-Summarizer (`localSummarizer`, default `off`, `₩0`):** When enabled with local `ollama` CLI (detected automatically by `KnowledgeMcp doctor`), `PreCompact`/`SessionEnd` spawn a detached background worker (0 network imports, loopback-only `OLLAMA_HOST` fail-closed, pre-redacted transcript tail) that persists up to 3 atomic memories via `KnowledgeMcp remember --batch-json --stdin` (full `ContentSecurityGuard` validation).
- **12-Class Secret Scan & `<private>` State Redaction:** Blocks 12 secret classes in file writes and shell commands without echoing matched values, and redacts `<private>` blocks + secrets before writing session state.
- **Untrusted-Repo `verifyCommand` Firewall + Shell Anti-Skip Gate:** Rejects destructive, network (`curl`/`wget`/`iwr`/`ssh`/`nc`), command-substitution (`$(...)`/backticks), or `| sh`/`eval` `verifyCommand` strings in both `init` and `Stop`, and blocks `--no-verify`, `git commit -n`, `--skip-tests`, `-DskipTests`, and `gradle -x test` during active `/goal`.
- **Honest Completion (`completed` vs `incomplete`):** `Stop` / `AfterAgent` isolates subagents via `ownerSessionId`, runs `verifyCommand`, and explicitly marks `status: "incomplete"` with `unverifiedReason` if continuations exhaust.
- **3 Orthogonal Skills:** `goal-harness`, `tdd-slice` (5-step minimal-change ladder + Never-Cut safety invariants + `[PROVEN]`/`[HYPOTHESIS]` handoff), and `compound-memory` (evidence-only memory + `shortcut:` debt tracking).

<details>
<summary>Configurable policy presets (<code>balanced</code> default, <code>strict</code>, <code>permissive</code>)</summary>

| Policy Key | `balanced` (Default) | `strict` | `permissive` |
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

## MCP Tools (9 Tools + 3 Prompts + 3 Resources)

<details open>
<summary>Full MCP tool, prompt, and resource reference (fixed 9 tools — zero bloat)</summary>

### Knowledge & Tech Radar (`knowledge_docs` — 5 tools)
| Tool | Parameters | Description |
| :--- | :--- | :--- |
| `search_tech_radar` | `query=""`, `kind?`, `limit=5` (max 10), `detail="standard"\|"compact"`, `queries?` (up to 5) | Hybrid Dual-FTS5 + SIMD vector RRF search (with relaxed OR fallback & single-round-trip `queries[]` fusion) returning summaries, `estTokens`, and `headings` previews |
| `get_item` | `id=""`, `section?`, `max_chars=32000`, `query?`, `ids?` (up to 10), `from_line?`, `line_count?` | Returns full body (`[500, 32000]` cap), batch multi-ID fetch (`ids`), line slicing (`from_line`/`line_count`), single `##`/`###` section, or **query-focused matching excerpts (`query`)**, plus `headings`, outgoing `linkedIds`, and incoming **`backlinks`** |
| `get_recent` | `kind?`, `since_days=7`, `limit=10`, `detail="standard"\|"compact"` | Lists recent summaries newest-first with `estTokens` & `headings` |
| `get_architecture_note` | `topic=""`, `limit=5`, `detail="standard"\|"compact"` | Hybrid search scoped strictly to personal ADR / troubleshooting notes (`kind='note'`) |
| `add_note` | `title`, `body_md`, `tags?` | Strips `<private>` & ephemeral tags, blocks secrets/BiDi spoofing, persists Markdown ADR with deterministic slug ID, and updates vector + `doc_links` backlink index |

### Multi-Agent Shared Memory (`agent_memories` — 4 tools)
| Tool | Parameters | Description |
| :--- | :--- | :--- |
| `remember` | `fact`, `category`, `project?`, `supersede_id?`, `ttl_days?`, `slot?`, `related_files?` | Strips `<private>` & ephemeral tags before embedding/storage, blocks 12 secret classes/BiDi/injections, merges near-duplicates, archives bitemporal history, and tracks `related_files` staleness |
| `recall` | `query=""`, `project?`, `category?`, `limit=5`, `include_history=false`, `around_id?` (ID or `"auto"`), `queries?`, `file?`, `date_start?`, `date_end?`, `detail="standard"\|"compact"` | Hybrid Dual-FTS5 + SIMD RRF memory search with category-aware recency decay + `isStale` ranking penalty, `file`/`date` filters, multi-query fusion, OR **Layer-2 chronological timeline** (`around_id` or 1-hop `"auto"`) |
| `get_project_context` | `project`, `limit_per_section=5`, `max_chars=8000` | Priority-budgeted (`[1000, 32000]` chars) session briefing: `activeCheckpoints`, handoffs/todos, decisions/gotchas, global preferences |
| `forget` | `id` | Permanently deletes a memory or checkpoint from SQLite and `vec0` immediately |

### MCP Prompts & Resources (0 Extra Tools)
- **Prompts:** `session_bootstrap(project)` · `capture_decision(project, summary, related_files?)` · `lean_review(project, scope?)`
- **Static Resource:** `knowledge://stats` (`application/json` — cache hit rate, estimated tokens saved, SIMD vector index mode, WAL & sidecar `qcache` stats)
- **Resource Templates:** `knowledge://item/{id}` (`text/markdown`) · `knowledge://context/{project}` (`application/json`)
</details>

---

## Multi-Agent Manual Setup, Local ONNX Models & CLI

<details>
<summary>Manual client configs (Claude Code, Codex CLI, Gemini CLI, Antigravity) + recommended 2-line rule</summary>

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

### Recommended 2-Line Rule (`AGENTS.md` / `CLAUDE.md` / `GEMINI.md`)
```markdown
1. At the start of a session or after compaction, call `knowledge` MCP `get_project_context(project="<repo>")` to restore active checkpoints, decisions, and gotchas.
2. Persist verified `preference`, `decision`, `gotcha`, `handoff`, or `checkpoint` facts via `remember` (1–2 sentences, include `related_files` for code-bound facts; wrap sensitive text in `<private>`).
```
</details>

<details>
<summary>Local ONNX embedding models comparison & CLI build/test commands</summary>

| Model | Size (Quantized) | Multilingual & Code Quality | Local CPU Load | Best For |
| :--- | :--- | :---: | :---: | :--- |
| **`multilingual-e5-small`** *(Default)* | 118M (~123 MB, 384d) | Good (ideal FTS5 companion) | **Very Low** (`✓ 3.4 ms` warm) | Standard laptops · 100–5,000 personal notes & memories |
| **`EmbeddingGemma-300M`** *(Future)* | ~300M (~300 MB) | **High** (Matryoshka 768->384d) | Low–Medium | Lightweight upgrade with Matryoshka truncation |
| **`Qwen3-Embedding-0.6B`** *(Future)* | ~600M (~600 MB, ~1.2 GB RAM) | **Top-tier** (32K context) | Medium (fast on Apple Silicon) | Large multi-thousand document corpora |
| **`BGE-M3`** *(Future)* | 568M (~580 MB+) | High | High | Multi-representation retrieval pipelines |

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

# Run full test suite (.NET + Python plugin)
dotnet test KnowledgeMcp.sln
python -m unittest discover -s plugins/solo-goal-harness/scripts -p "test_*.py" -v

# Run local performance benchmark harness (synthetic temp DB)
dotnet run -c Release --project bench/KnowledgeMcp.Bench -- --docs 1000 --memories 500 --iterations 200 --repeat 3
```

**Prebuilt Release Platforms:** Windows x64 (`win-x64`, `vec0.dll`) · macOS Apple Silicon (`osx-arm64`, `vec0.dylib`, ad-hoc signed) · Linux x64 (`linux-x64`, `vec0.so`) · Linux ARM64 (`linux-arm64`, `vec0.so`).
</details>

<details>
<summary>Changelog (<code>v2.8.0</code> -> <code>v1.0.0</code>) & Product Positioning Docs</summary>

- Product positioning SSOT: [`.agents/product-marketing.md`](.agents/product-marketing.md)
- Security policy & threat model: [`SECURITY.md`](SECURITY.md)

### [`v2.9.1`](https://github.com/tjdskaqks/knowledge-mcp/releases/tag/v2.9.1) — Expiry Tombstone Propagation, Content-Hash Tombstone Matching & Retroactive Backfill (`161/161` Tests)
- **Soft-Tombstone Expiry (`MemoryRepository.cs`, `ConsolidationService.cs`)**: Unified TTL expiration across `PruneExpiredCoreAsync` and `consolidate` to soft-tombstone (`deleted_at`, `valid_to`, `superseded_by = 'expired:ttl'`, `slot_version + 1`, `hlc`) instead of hard-deleting, so Op-Log sync deterministically propagates expirations across devices.
- **Content-Hash Tombstone Replay & Retroactive Backfill (`OpLogSyncService.cs`)**: Incoming `tombstone` ops now fall back to `content_hash` matching when `entityId`s diverged across devices; `ExportLocalOpsAsync` also backfills retroactive `tombstone` ops for previously hard-purged expired memories still present in `oplog-*.jsonl` so diverged devices converge to identical active counts and `localStateHash` (**161/161 automated tests**: `122 .NET` + `39 Python`).

### [`v2.9.0`](https://github.com/tjdskaqks/knowledge-mcp/releases/tag/v2.9.0) — `consolidate` CLI, `recall(as_of)`, Unified Note Op-Log Sync, Optional AEAD Encryption, `export-mirror` & `doctor --sync` (`160/160` Tests)
- **Offline Maintenance (`KnowledgeMcp consolidate [--dry-run] [--json]`)**: Deterministic pass archives expired TTL memories (`superseded_by = 'expired:ttl'`, zero silent deletion), flags broken `related_files`, cleans orphan vectors, and reports duplicate content-hash groups; creates an online SQLite snapshot before writing.
- **Point-in-Time Query (`recall(..., as_of?)`)**: Queries memories valid at an exact ISO-8601 timestamp using `valid_from`/`valid_to`/`deleted_at` without adding any new MCP tools (still 9 tools).
- **Unified Note Op-Log Sync + Optional AEAD Encryption + `doctor --sync`**: Notes (`kind='note'`) sync via the same per-device `oplog-<device>.jsonl` with content-hash dedupe; optional `--passphrase` / `--passphrase-env` enables `.NET` BCL `AesGcm` (`ENC1:`) encryption (default OFF); `doctor --sync <dir>` compares local state hashes against remote oplogs to detect drift early.
- **Read-Only Markdown Mirror (`export-mirror`) & Derived Entity Index**: `export-mirror` writes a `READ_ONLY_MIRROR.md` sentinel and `DocumentImporter` refuses reverse-import (preserving SQLite as single source of truth). Derived `entity_mentions` index is rebuildable with search boost default OFF (`KNOWLEDGE_MCP_ENTITY_BOOST=1`) since `multilingual-e5-small` already achieves `Recall@5 100.0%` / `MRR 1.000` at `3.4 ms` warm CPU median (**160/160 automated tests**: `121 .NET` + `39 Python`).

### [`v2.8.1`](https://github.com/tjdskaqks/knowledge-mcp/releases/tag/v2.8.1) — Op-Log Content-Hash Dedupe & Superseded History Guard (`153/153` Tests)
- Added deterministic content-hash dedupe (`deduped` count in `sync --dry-run --json` and `--json`) so divergent `entityId`s from pre-Op-Log migrations remap cleanly without duplicating memories, plus a superseded-history guard preventing archived rows from resurrecting as active.

### [`v2.8.0`](https://github.com/tjdskaqks/knowledge-mcp/releases/tag/v2.8.0) — Eval Harness (`eval`), Schema v3 (ULID + HLC + Tombstones), Op-Log File Sync (`sync --dir`) & Lossless >500-Char Split (`151/151` Tests)
> *Design rationale: Implements the 2026-12-30 AI architecture consensus (Muse, Gemini, Claude + 172-source Deep Research) for multi-device sync integrity and offline eval gates while preserving single-binary, fixed 9-tool, zero-LLM-write, zero-telemetry constraints.*
- **Offline Evaluation Harness (`KnowledgeMcp eval [--json]`)**: Measures bilingual `Recall@k`, `MRR`, duplicate/contradiction guardrails, and `<= 2,048 B` session banner token/byte budget before any threshold or model change.
- **Schema v3 Integrity Core (`KnowledgeDb.cs`, `UlidGenerator.cs`, `HybridLogicalClock.cs`)**: Auto-creates `.pre-schema-v3.bak` and adds monotonic ULIDs, HLC (`ts:counter:device`), `slot_version` CAS, `valid_from`/`valid_to`, tombstones (`deleted_at`), `sync_scope` (`shared`|`local_only`), `reuse_count`, `pinned`, `embedding_model` tag, and `sync_conflicts` quarantine. `export-notes` emits explicit `kind: note` frontmatter; `import-notes` automatically skips `kind: agent_memories` files and enforces Workspace Jail.
- **Per-Device Append-Only Op-Log Sync (`KnowledgeMcp sync --dir <path> [--dry-run]`)**: Each device appends only to its own `oplog-<device>.jsonl` (excluding FTS5/embeddings, rebuilt locally), creates an automatic pre-sync online SQLite snapshot, supports `--dry-run` merge reports, isolates concurrent branch conflicts via HLC + `slot_version` + `parent_hash`, propagates tombstones, and re-applies `ContentSecurityGuard` on every incoming op.
- **Zero Silent Loss & Guardrails**: Inputs >500 chars to `remember` are deterministically split (zero LLM) into a `<=500`-char summary + auto-linked detail note (`detailDocId`, `wasSplit: true`); adds configurable `KNOWLEDGE_MCP_SIMILAR_THRESHOLD` + `similarIds` warning + `reuse_count` tracking and priority banner packing (`pinned` -> active slot -> recency -> `reuse_count`) in `goal_guard.py` (**151/151 automated tests**: `112 .NET` + `39 Python`).

### [`v2.7.0`](https://github.com/tjdskaqks/knowledge-mcp/releases/tag/v2.7.0) — Local Multimodal Document Ingestion & Zero-LLM OS OCR (PDF, Scanned PDF, Excel `.xlsx`, CSV/TSV, Word, PPT, SVG & Images, `146/146` Tests)
- **Markdown-Normalized Multimodal Ingestion (`src/KnowledgeMcp/Ingestion/`, Fixed 9 Tools & Schema v2)**: `KnowledgeMcp import <file-or-dir>` (backwards-compatible with `import-notes`) indexes `.md`, `.txt`, `.pdf` (`PdfPig` Apache-2.0 with `CVE-2026-135173` fix + automatic zero-LLM OCR on scanned PDF embedded images), `.xlsx` (pure-BCL OOXML with date serials, sparse columns & multi-sheet tables), `.csv`/`.tsv` (RFC 4180), `.docx`, `.pptx` (numerically ordered slides + speaker notes), `.svg`, and raster images with `## Page N` / `## Sheet:` / `## Slide N` headings ready for `get_item(section|query)`.
- **3-OS Zero-LLM Offline OCR (`LocalOcrEngine.cs`)**: `--ocr` (and automatic fallback when `--vision` / single-file image import runs without Ollama) executes Windows built-in `Windows.Media.Ocr` (~0.5s), macOS built-in Apple Vision (`osascript` JXA), or Linux `tesseract` CLI completely offline at `$0`, reported via `Local OCR` in `doctor`.
- **Security & Performance Hardening**: XXE-prohibited XML parsing (`DtdProcessing.Prohibit`, `XmlResolver=null`), byte-counted ZIP-bomb protection, OOXML relationship path-traversal blocking, CLI-only file ingestion (zero MCP LFI surface), env-var (`KMCP_OCR_IMAGE`) & `ArgumentList` command-injection prevention, loopback-only `OLLAMA_HOST` fail-closed guard, 12-class secret redaction + BiDi stripping + prompt-injection neutralization on Vision/OCR output, O(1) `source_url`+`published_at` incremental pre-skip, and collision-free IDs (`note:spec`, `note:spec-pdf`, `note:spec-xlsx`) (**146/146 automated tests**: `107 .NET` + `39 Python`).

### [`v2.6.0`](https://github.com/tjdskaqks/knowledge-mcp/releases/tag/v2.6.0) — 9-Tool Audit & Deduplication, Table-Isolated Cache/SIMD & Qwen 3.5 On-Device Summarizer (`132/132` Tests)
- **On-Device LLM Summarizer Upgrade (`HardwareProbe.cs`, `goal_guard.py`)**: Prioritized 2026 local models (`qwen3.5:4b` -> `qwen3.5:2b` -> `qwen2.5:3b`), excluded embedding-only models (`nomic-embed-text`, `bge-m3`, `qwen3-embedding`), added automatic `ollama run --think=false` + pre-parse `<think>...</think>` stripping, Windows `%LOCALAPPDATA%\Programs\Ollama\ollama.exe` discovery, Windows `cp949` UTF-8 `stdin` fix (`Program.cs` UTF-8 `StreamReader` + `ensure_ascii=True`), and multi-flag `config --set` (`action="extend"`). Verified live on `i7-1360P` laptop CPU: **`9.8s` warm / `21.2s` cold**.
- **Performance & Deduplication**: Split `doc_write_gen` / `mem_write_gen` so `remember()` keeps document `ReadCache` and document SIMD vector snapshots warm; fused `get_project_context` into 1 `UNION ALL` SQL query (`0.328 ms` p50); upgraded `ReadCache` to TTL-first + oldest-25% targeted eviction with stale-generation overwrite guard; added `SearchValues<string>` SIMD fast-path in `ContentSecurityGuard`; batched `GetBacklinksBatchAsync` in `get_item(ids)`; parallelized `SearchMultiQueryAsync`/`RecallMultiQueryAsync` via `Task.WhenAll` + `RankFusion.FuseMany`/`MergeUnique`; fixed `LocalOnnxEmbeddingProvider` lock-free `Volatile` init and throttled `PersistentQueryVectorCache` eviction checks.
- **9-Tool Edge-Case & Security Audit Fixes**: Fixed out-of-range `from_line` 32 KB leak & `int.MaxValue` overflow in `get_item`, preserved CommonMark `## C#`/`## F#` headings & snippets, added secret/BiDi checks to `add_note(tags)`, sanitized `SimilarExisting` vector neighbors & expiry checks, enabled empty-query filtered `recall` + `around_id="auto"`, canonicalized timezone `date_start`/`date_end` bounds, fixed `RememberCliService` `Merged`/`Superseded` counts, scoped `apply_patch` scan to added `+` lines, scoped `fileContextHint` to project, supplemented active sessions with up to 2 `global` preferences, and bypassed Windows Store Python stubs in `run-py.cmd` (**132/132 automated tests**: `93 .NET` + `39 Python`).

### `v2.5.0` — Visible SessionStart/Compaction Memory Restore & Opt-In On-Device LLM Auto-Summarizer
- Added read-only `SessionStart`, `PreCompact`, and Gemini `PreCompress` -> `BeforeAgent` memory recovery with 3–5 line visible `systemMessage` banners in Claude Code & Gemini CLI for both regular and `/goal` sessions, plus opt-in loopback-only `ollama` background summarization piping into `KnowledgeMcp remember --batch-json --stdin`.

### `v2.4.0` — 100x+ Local Retrieval Speedup (Dual-FTS5 + In-Memory SIMD + Zero-Copy ONNX + Sidecar `qcache`)
- Added Schema v2 (`docs_fts_trigram`, `doc_links`, `kv_meta`), `TensorPrimitives.Dot` in-memory SIMD vector search, zero-copy `OrtValue` ONNX inference, sidecar `knowledge.qcache.sqlite`, `queries[]`, batch `get_item(ids)`, `backlinks`, and `knowledge://stats`.

### `v2.3.0` — Claude-Mem + Context-Mode Strengths, Security Hardening & CI Zero-Telemetry Enforcement
- **Security Hardening & CI Zero-Telemetry (`SECURITY.md`, `SecurityEnforcementTests.cs`)**: Added automated static network audit proving zero outbound network calls during `serve` and in `goal_guard.py`; expanded secret detection from 8 -> **12 classes** (adding Stripe live/restricted, HuggingFace, npm, DB URIs with passwords) across C# & Python; added `<private>...</private>` pre-embedding/pre-storage redaction (fail-closed if unclosed) and recursive context-tag stripping (`<solo_goal_state>`, `<claude-mem-context>`) on `remember`, `add_note`, `import-notes`, and `export-notes`; enforced `0600` Unix DB file permissions, `export-notes` path-containment guard, and HTTPS external URI validation on model downloads.
- **Claude-Mem Layer-2 Timeline & Context-Mode Smart Excerpts (Still 9 Tools)**: Added `recall(..., around_id?)` chronological neighborhood timeline (`[older..., anchor, newer...]`, cached via `ReadCache`, sanitized on read) and `get_item(..., query?)` heading-aware query-focused excerpt extraction (>80% token reduction on large docs).
- **`solo-goal-harness v2.3.0`**: Added untrusted-repo `verifyCommand` injection firewall in both `init` and `Stop` (blocks destructive commands, network exfil, command substitution, encoded PowerShell, `| sh`, `eval`), synced 12 secret patterns, redacted `<private>` and secrets before saving session state, and upgraded `<solo_goal_state>` to priority-weighted `<= 2,048 B` assembly with `recent_edits` (**99/99 automated tests**: 75 `.NET` + 24 `Python`).

### `v2.2.0` — Content Security Guard, Hardware Fit Matrix (`doctor --json`), Cold-Start Resilience & Proof-Driven Harness
- Added `ContentSecurityGuard` (8 secrets, BiDi spoofing, prompt injection write reject + read `[BLOCKED]` neutralization), personal-note boost (`+0.0005`), zero-dep `.NET 11` `HardwareProbe` + `EmbeddingFitEvaluator` + ONNX auto-tuning + `doctor --json` + `setup --profile=auto` + `SkillHygieneScanner`, orphan `-wal`/`-shm` guard + cold-start retries, `get_project_context(max_chars)`, `lean_review` prompt, and `solo-goal-harness v2.2.0` (shell test-bypass gate, `incomplete` status, `<= 2,048 B` compaction block, Gemini `PreCompress`->`BeforeAgent`).

### `v2.1.0` — Schema v1 Storage Perf, Cross-Process Cache, Bitemporal Memory, MCP Prompts/Resources & 4-Agent Secret Scan
- Schema v1 migration (`rid`, trailing `body_md`, `published_at` index, `write_gen` triggers), cross-process `ReadCache` (`401x` repeated search / `279x` recall / `43.3x` uncached `get_recent`), bitemporal history + category-aware recency decay, `detail="compact"`, `max_chars`, MCP prompts & resource templates, 8-pattern secret scan, and native Gemini/Codex hooks.

### `v2.0.0` — 30-Second Setup, Freshness Tracking & Universal Multi-Agent Harness
- `setup` / `doctor` + 1-line OS installers, `estTokens` / `headings` telemetry, `[[wikilinks]]` `linkedIds`, `related_files` -> `isStale`, `export-notes`, 4-agent `solo-goal-harness`, 3-OS CI, and `linux-arm64` releases.

### `v1.2.0` / `v1.1.0` / `v1.0.0`
- `v1.2.0`: `checkpoint` category, atomic `slot` overwrite, initial `solo-goal-harness`.
- `v1.1.0`: Physically isolated `agent_memories` (`remember`, `recall`, `get_project_context`, `forget`) with local ONNX deduplication.
- `v1.0.0`: Single-binary `.NET 11` STDIO MCP server with hybrid FTS5 + `sqlite-vec` + ONNX RRF search.
</details>

---

## License

[MIT](LICENSE)
