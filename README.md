# KnowledgeMcp

**English** | [한국어](README.ko.md)

[![Latest Release](https://img.shields.io/github/v/release/tjdskaqks/knowledge-mcp?display_name=tag&color=512BD4)](https://github.com/tjdskaqks/knowledge-mcp/releases/latest)
[![CI](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/ci.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![MCP Tools](https://img.shields.io/badge/MCP%20Tools-9%20(Zero%20Bloat)-10B981)](#mcp-tools-9-tools--3-prompts--2-resources)
[![Zero Telemetry](https://img.shields.io/badge/Telemetry-0%20(CI%20Enforced)-0EA5E9)](SECURITY.md)

### Share local memory across Claude Code, Codex CLI, Gemini CLI & Antigravity — at `$0/mo`, with CI-enforced zero telemetry.

Stop re-explaining your architecture every time you compact a session or switch coding agents. `KnowledgeMcp` puts hybrid semantic + keyword search (**SQLite WAL + FTS5 trigram + `sqlite-vec` + local CPU ONNX**), **3-layer progressive disclosure**, **`<private>` pre-embedding redaction**, and a **4-agent autonomous `/goal` safety harness** into a single `.NET 11` binary — with zero Docker containers, zero background LLM fees, and `0.030 ms` cached lookups.

**[Install in 30s](#30-second-install)** · **[Download Latest Release](https://github.com/tjdskaqks/knowledge-mcp/releases/latest)** · **[Why KnowledgeMcp](#why-knowledge-mcp)** · **[Security Model](SECURITY.md)** · **[Benchmarks](#measured-performance)** · **[Solo Goal Harness](#bundled-4-agent-goal-harness-pluginssolo-goal-harness)**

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

# Inspect DB, CPU SIMD/RAM, Embedding Fit Matrix, cold/warm ONNX latency, and Skill Hygiene
~/.knowledge-mcp/KnowledgeMcp doctor
~/.knowledge-mcp/KnowledgeMcp doctor --json
```
</details>

---

## What You Get in Practice

- **1. Multi-Agent Shared Memory with 3-Layer Progressive Disclosure**
  - **Layer 1 (Compact Index):** `search_tech_radar` / `get_recent` / `get_architecture_note` return `detail="compact"` rows with `estTokens` and `headings` previews (never dumping raw bodies).
  - **Layer 2 (Chronological Timeline):** `recall(query="", around_id="mem:...")` inspects surrounding memories before and after any decision or gotcha without loading the entire history.
  - **Layer 3 (Targeted Extraction):** `get_item(id, section="...")` extracts one heading, and **`get_item(id, query="...")`** extracts only the highest-scoring heading-aware excerpts (>80% token reduction on 10 KB+ specs), alongside `[[wikilinks]]` `linkedIds`.
- **2. Sub-Millisecond Cross-Process Cache + Local CPU Semantic Search**
  - SQLite `write_gen` triggers invalidate in-process `ReadCache` across concurrent MCP clients (`0.030 ms` repeated search, `0.022 ms` repeated recall, `0.054 ms` uncached `get_recent`, `5.5 ms` warm CPU ONNX) while refreshing `related_files` -> `isStale` live on every read.
  - Pure `.NET 11` `HardwareProbe` detects CPU cores, SIMD (`AVX-VNNI`/`AVX2`/`NEON`), OS RAM (plus Linux cgroup v2), and disk space to auto-tune ONNX threads and print a conservative sidecar **Embedding Fit Matrix** in `doctor`.
- **3. Security-First Privacy & Defense-in-Depth ([`SECURITY.md`](SECURITY.md))**
  - **CI-Enforced Zero Telemetry:** `SecurityEnforcementTests.cs` statically scans `src/KnowledgeMcp/` and `goal_guard.py` on every push across Linux, macOS, and Windows to guarantee zero outbound calls during `serve`.
  - **`<private>` Pre-Embedding Redaction:** Content inside `<private>...</private>` (fail-closed if unclosed) is redacted to `[REDACTED]` *before* ONNX embedding, SQLite indexing, or Markdown export; recursive hook blocks (`<solo_goal_state>`, `<claude-mem-context>`) are stripped automatically.
  - **12-Class Secret & Prompt-Injection Guard:** Rejects 12 credential patterns (AWS, GitHub, Anthropic, OpenAI, Google, Slack, PEM, Stripe, HuggingFace, npm, DB URIs — never echoing matched values), BiDi spoofing, and prompt injections on write; neutralizes tampered legacy rows at read time as `[BLOCKED: ... — forget('<id>')]`; enforces `0600` DB permissions on Linux/macOS.
- **4. Proof-Driven 4-Agent Autonomous `/goal` Harness**
  - Bundled `plugins/solo-goal-harness` runs native hooks across **Antigravity**, **Claude Code**, **Gemini CLI** (including `PreCompress` -> `BeforeAgent`), and **Codex CLI**: blocks destructive commands, 12 secret leaks, shell test-bypass flags (`--no-verify`, `git commit -n`, `-DskipTests`, `gradle -x test`), and poisoned untrusted-repo `verifyCommand` payloads; restores compaction state in a clock-free `<= 2,048 B` priority-weighted `<solo_goal_state>` block.

---

## Why KnowledgeMcp?

`KnowledgeMcp` combines the highest-leverage ideas from `claude-mem`, `context-mode`, `OpenMemory`, `Basic Memory`, `llmfit`, `ponytail`, and `hermes-agent` into one MIT-licensed binary without extra LLM bills or runtime sprawl:

| Capability | **KnowledgeMcp** | `claude-mem` | `context-mode` | `OpenMemory` / `Mem0` | `Basic Memory` |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **Runtime footprint** | **1 binary (`.NET 11`) + 1 SQLite file** | Node + SQLite + Chroma | Node 24 + SQLite + Git Bash | Python + Docker + Vector DB | Python + SQLite + MD |
| **Extra LLM cost for memory** | **`$0` (0 background LLM calls)** | Background LLM calls | `$0` | Per-turn LLM extraction | `$0` |
| **Cross-agent shared memory** | **Claude · Codex · Gemini · Antigravity** | Claude-centric | Per-project hooks | API-centric | MCP clients |
| **Hybrid search (FTS5 + local ONNX)** | **Yes (`trigram` + `sqlite-vec` + E5)** | Yes (Chroma) | FTS5 only (no vectors) | Vector-heavy | FTS + graph |
| **3-Layer disclosure (`index` -> `timeline` -> `query` excerpt)** | **Yes (`compact` + `around_id` + `get_item(query)`)** | Yes (`search`/`timeline`/`get`) | Smart snippets (`ctx_search`) | Full facts | Markdown files |
| **Privacy & security guarantees** | **CI zero-telemetry · `<private>` · 12 secrets · BiDi/injection · `0600` DB** | `<private>` tags | CI zero-telemetry · proxy surface | Cloud/API dependent | Local files |
| **Code staleness & bitemporal history** | **`related_files` -> `isStale` · `validTo`/`supersededBy`** | Session timeline | Session events | Versioning | Manual notes |
| **Deterministic 4-agent `/goal` hooks** | **Bundled `solo-goal-harness` (0 deps)** | Capture hooks | Proxy/compaction hooks | — | — |
| **License** | **MIT** | AGPL-3.0 | ELv2 (source-available) | Apache-2.0 | AGPL-3.0 |

---

## Measured Performance

Measured with `bench/KnowledgeMcp.Bench` (`--docs 1000 --memories 500 --iterations 200 --repeat 3`, real `multilingual-e5-small` ONNX + `sqlite-vec`, Windows x64 CPU):

| Workload (p50 latency) | `v2.0.0` Baseline | Current (Uncached) | Current (`ReadCache`) | Speedup |
| :--- | :---: | :---: | :---: | :---: |
| Repeated hybrid search (`search_tech_radar`) | `12.042 ms` | `2.727 ms` (`4.4x`) | **`0.030 ms`** | **401x** |
| Shared memory recall (`recall`) | `6.142 ms` | `1.238 ms` (`5.0x`) | **`0.022 ms`** | **279x** |
| Recent items listing (`get_recent`) | `2.338 ms` | **`0.054 ms`** (`43.3x`) | **`0.024 ms`** | **97x** |
| Session briefing (`get_project_context`) | `0.440 ms` | `0.223 ms` (`2.0x`) | **`0.026 ms`** | **17x** |
| Short 2-char CJK/code query (`LIKE`) | `9.092 ms` | **`2.083 ms`** | — | **4.4x** |
| Warm hybrid search (50 distinct queries) | `25.008 ms` | **`10.930 ms`** | — | **2.3x** |
| Bulk ONNX passage indexing (`200 docs`) | `14.71 docs/s` | **`16.45 docs/s`** | — | **1.12x** |

> 100x+ speedups apply to repeated reads served from cross-process `write_gen`-invalidated `ReadCache`; uncached reads also speed up `2x–43x` via trailing `body_md` layout, `published_at` indexing, query embedding LRU caching, throttled pruning, and parallel hybrid execution.

<details>
<summary>Live <code>KnowledgeMcp doctor</code> output (hardware probe, cold/warm split, Embedding Fit Matrix & Skill Hygiene)</summary>

```text
======================================================================
 KnowledgeMcp Doctor — v2.3.0 (win-x64)
======================================================================
 Hardware       : 16 logical cores | X64 (AVX-VNNI, AVX2)
 Memory / Disk  : 18.0 GB avail / 31.6 GB total | 655.2 GB free
 ONNX Tuning    : intra_op=6, inter_op=1, batch_parallel=4
 DB Path        : ~/.knowledge-mcp/knowledge.sqlite
 SQLite WAL     : OK
 Knowledge Docs : 384 docs (384 vectorized)
 Agent Memories : 28 active (28 vectorized)
 sqlite-vec     : LOADED
 Local ONNX     : READY (multilingual-e5-small)
 ONNX Latency   : cold=1256.2 ms | warm median=✓ 5.5 ms (384-dim cosine)
 Skill Hygiene  : PASS (3 skills scanned, 0 issues)
 MCP Clients    : Antigravity, Gemini CLI
----------------------------------------------------------------------
 Embedding Fit Matrix (Sidecar RAM budget: 7.20 GB)
 Profile                   Dim    Disk  Est RSS     Latency  Fit       Status
 FTS5-only                   -    0 MB    25 MB    ~ 0.5 ms  Perfect   (supported)
 multilingual-e5-small     384  123 MB   350 MB    ✓ 5.5 ms  Perfect   [ACTIVE]
 EmbeddingGemma-300M       768  300 MB   650 MB   ~ 13.8 ms  Perfect   (future / MRL 384d)
 Qwen3-Embedding-0.6B     1024  600 MB  1200 MB   ~ 29.0 ms  Perfect   (future / MRL 384d)
 BGE-M3                   1024  580 MB  1500 MB   ~ 38.2 ms  Perfect   (future)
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

    subgraph Engine["KnowledgeMcp v2.3 (Single .NET 11 Binary · 0 Telemetry)"]
        MCP["9 MCP Tools + 3 Prompts\n+ 2 Resource Templates"]
        SEC["ContentSecurityGuard\n<private> · 12 Secrets · BiDi · Injection"]
        CACHE["Cross-Process ReadCache\n(SQLite write_gen invalidation)"]
        RRF["Hybrid Search + Timeline\nFTS5 Trigram + sqlite-vec RRF + around_id"]
        ONNX["Local ONNX Runtime\nHardware-Tuned CPU Threads ($0)"]
        CLI["CLI: setup --profile · doctor --json\ncollect · import/export-notes · embed"]
    end

    subgraph Storage["~/.knowledge-mcp/knowledge.sqlite (WAL · 0600 on Unix)"]
        DOCS["knowledge_docs\n(stable rid, trailing body_md)\nADRs, Notes, Tech Radar"]
        MEM["agent_memories\n(bitemporal valid_to + decay)\nDecisions, Gotchas, Checkpoints"]
        MD["Markdown Vault\nnotes/*.md <-> [[wikilinks]]"]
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

**Physical Table Isolation:** `knowledge_docs` (curated ADRs, notes, tech radar) and `agent_memories` (working memory, preferences, checkpoints) use separate FTS5 and `vec0` tables so ephemeral session notes never pollute technical reference search.

---

## Bundled 4-Agent `/goal` Harness (`plugins/solo-goal-harness`)

Included in the repo and every release archive, [`plugins/solo-goal-harness`](plugins/solo-goal-harness/README.md) runs deterministic Python stdlib hooks across **Antigravity**, **Claude Code**, **Gemini CLI**, and **Codex CLI**:

- **Priority-Weighted Compaction Recovery (`<= 2,048 B`, clock-free):** `SessionStart` + Gemini `PreCompress` -> `BeforeAgent` inject `<solo_goal_state>` prioritizing `open_errors` > `pending_slices` + `dirty_since_last_verify` > `last_passed` (`--evidence`) > `recent_edits`, preserving KV prompt caches (silent when idle).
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
| `stopVerify` | `true` | `true` | `true` |
| `maxIdenticalFailures` | `3` | `2` | `5` |

```bash
python plugins/solo-goal-harness/scripts/goal_guard.py config --show
python plugins/solo-goal-harness/scripts/goal_guard.py config --preset strict
```
</details>

---

## MCP Tools (9 Tools + 3 Prompts + 2 Resources)

<details open>
<summary>Full MCP tool, prompt, and resource reference (fixed 9 tools — zero bloat)</summary>

### Knowledge & Tech Radar (`knowledge_docs` — 5 tools)
| Tool | Parameters | Description |
| :--- | :--- | :--- |
| `search_tech_radar` | `query`, `kind?`, `limit=5` (max 10), `detail="standard"\|"compact"` | Hybrid FTS5 + `sqlite-vec` RRF search (with personal-note tie-break boost) returning summaries, `estTokens`, and `headings` previews |
| `get_item` | `id`, `section?`, `max_chars=32000`, `query?` | Returns full body (`[500, 32000]` cap), a single `##`/`###` section, or **query-focused matching excerpts (`query`)**, plus `headings` and `[[wikilink]]` `linkedIds` |
| `get_recent` | `kind?`, `since_days=7`, `limit=10`, `detail="standard"\|"compact"` | Lists recent summaries newest-first with `estTokens` & `headings` |
| `get_architecture_note` | `topic`, `limit=5`, `detail="standard"\|"compact"` | Hybrid search scoped strictly to personal ADR / troubleshooting notes (`kind='note'`) |
| `add_note` | `title`, `body_md`, `tags?` | Strips `<private>` tags, blocks secrets/BiDi spoofing, persists Markdown ADR with deterministic slug ID, and updates vector index |

### Multi-Agent Shared Memory (`agent_memories` — 4 tools)
| Tool | Parameters | Description |
| :--- | :--- | :--- |
| `remember` | `fact`, `category`, `project?`, `supersede_id?`, `ttl_days?`, `slot?`, `related_files?` | Strips `<private>` tags before embedding/storage, blocks 12 secret classes/BiDi/injections, merges near-duplicates, archives bitemporal history, and tracks `related_files` staleness |
| `recall` | `query=""`, `project?`, `category?`, `limit=5`, `include_history=false`, `around_id?` | Hybrid RRF memory search with category-aware recency decay + `isStale` flags, OR **Layer-2 chronological timeline** around `around_id` |
| `get_project_context` | `project`, `limit_per_section=5`, `max_chars=8000` | Priority-budgeted (`[1000, 32000]` chars) session briefing: `activeCheckpoints`, handoffs/todos, decisions/gotchas, global preferences |
| `forget` | `id` | Permanently deletes a memory or checkpoint from SQLite and `vec0` immediately |

### MCP Prompts & Resource Templates (0 Extra Tools)
- **Prompts:** `session_bootstrap(project)` · `capture_decision(project, summary, related_files?)` · `lean_review(project, scope?)`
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
| **`multilingual-e5-small`** *(Default)* | 118M (~123 MB, 384d) | Good (ideal FTS5 companion) | **Very Low** (`~5.5 ms` warm) | Standard laptops · 100–5,000 personal notes & memories |
| **`EmbeddingGemma-300M`** *(Future)* | ~300M (~300 MB) | **High** (Matryoshka 768->384d) | Low–Medium | Lightweight upgrade with Matryoshka truncation |
| **`Qwen3-Embedding-0.6B`** *(Future)* | ~600M (~600 MB, ~1.2 GB RAM) | **Top-tier** (32K context) | Medium (fast on Apple Silicon) | Large multi-thousand document corpora |
| **`BGE-M3`** *(Future)* | 568M (~580 MB+) | High | High | Multi-representation retrieval pipelines |

```bash
KnowledgeMcp setup [--profile auto|fts5|e5-small] [--skip-model] [--force-model] [--no-plugin] [--dry-run] [--clients=...] [--ram-mb <MB>]
KnowledgeMcp doctor [--db <path>] [--json] [--ram-mb <MB>]
KnowledgeMcp serve [--db <path>]
KnowledgeMcp collect [--db <path>]
KnowledgeMcp import-notes <dir> [--db <path>]
KnowledgeMcp export-notes <out-dir> [--notes-only] [--db <path>]
KnowledgeMcp embed [--db <path>] [--reindex]

# Run all 75 .NET tests + 24 Python plugin tests = 99 tests
dotnet test KnowledgeMcp.sln
python -m unittest discover -s plugins/solo-goal-harness/scripts -p "test_*.py" -v

# Run local performance benchmark harness (synthetic temp DB)
dotnet run -c Release --project bench/KnowledgeMcp.Bench -- --docs 1000 --memories 500 --iterations 200 --repeat 3
```

**Prebuilt Release Platforms:** Windows x64 (`win-x64`, `vec0.dll`) · macOS Apple Silicon (`osx-arm64`, `vec0.dylib`, ad-hoc signed) · Linux x64 (`linux-x64`, `vec0.so`) · Linux ARM64 (`linux-arm64`, `vec0.so`).
</details>

<details>
<summary>Changelog (<code>v2.3.0</code> -> <code>v1.0.0</code>) & Product Positioning Docs</summary>

- Product positioning SSOT: [`.agents/product-marketing.md`](.agents/product-marketing.md)
- Security policy & threat model: [`SECURITY.md`](SECURITY.md)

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
