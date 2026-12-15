# KnowledgeMcp

**English** | [한국어](README.ko.md)

[![CI](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/ci.yml/badge.svg)](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/ci.yml)
[![Release](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/release.yml/badge.svg)](https://github.com/tjdskaqks/knowledge-mcp/actions/workflows/release.yml)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![.NET 11](https://img.shields.io/badge/.NET-11%20Single%20Binary-512BD4)](https://dotnet.microsoft.com/)
[![MCP Tools](https://img.shields.io/badge/MCP%20Tools-9%20(Zero%20Bloat)-10B981)](#mcp-tools-9-tools-zero-tool-bloat)

> **Zero-cost ($0/mo), single-binary local Memory + Knowledge MCP server & Universal Autonomous Goal Harness**  
> One SQLite WAL file (`knowledge.sqlite`), local hybrid search (**FTS5 trigram + `sqlite-vec` + quantized multilingual ONNX**), **zero Docker/Python/cloud LLM fees**, shared simultaneously across **Claude Code**, **OpenAI Codex CLI**, **Gemini CLI**, and **Antigravity**.

---

## 30-Second Quickstart

One command installs the prebuilt single-file binary, downloads & SHA-256-verifies the local multilingual ONNX embedding model (~123 MB), auto-configures your installed MCP clients (with `.bak` backups), and runs `doctor`:

### macOS (Apple Silicon) & Linux (x64 / arm64)
```bash
curl -fsSL https://raw.githubusercontent.com/tjdskaqks/knowledge-mcp/master/scripts/install.sh | bash
```

### Windows (PowerShell)
```powershell
irm https://raw.githubusercontent.com/tjdskaqks/knowledge-mcp/master/scripts/install.ps1 | iex
```

<details>
<summary>Optional setup flags (offline / dry-run / selective clients)</summary>

```bash
# Preview changes without writing client configs
~/.knowledge-mcp/KnowledgeMcp setup --dry-run

# FTS5-only ultra-lightweight setup (skip 123 MB ONNX download)
~/.knowledge-mcp/KnowledgeMcp setup --skip-model

# Configure only specific clients (antigravity, claude, codex, gemini)
~/.knowledge-mcp/KnowledgeMcp setup --clients=claude,codex

# Auto-select FTS5-only vs multilingual-e5-small based on host RAM/disk
~/.knowledge-mcp/KnowledgeMcp setup --profile=auto

# Check DB, hardware SIMD/RAM, Embedding Fit Matrix, cold/warm ONNX latency, & skill hygiene (or --json)
~/.knowledge-mcp/KnowledgeMcp doctor --json
```
</details>

---

## Why KnowledgeMcp? (Comparison)

KnowledgeMcp combines the best ideas from top open-source agent memory MCPs and autonomous harnesses while removing their operational friction:

| Capability | **KnowledgeMcp `v2.2`** | `claude-mem` | `OpenMemory` / `Mem0` | `Basic Memory` | Raw `/goal` / Ralph Loops |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **Runtime footprint** | **1 binary (.NET 11) + 1 SQLite file** | Node + SQLite + Chroma | Python + Docker + Qdrant/Postgres | Python + SQLite + Markdown | Prompt-only / shell loop |
| **Extra LLM cost for memory** | **$0** (host agent + local ONNX) | Extra API calls | Extra API calls per turn | $0 | Unbounded retry burn |
| **Cross-agent shared memory** | **Claude + Codex + Gemini + Antigravity** | Claude-focused | API-centric | MCP clients | Single harness |
| **Hybrid search (FTS5 + Vector + RRF)** | **Yes** (`trigram` + `sqlite-vec` + E5) | Yes | Vector-heavy | FTS + graph | No |
| **Token-budget telemetry & 3-tier read** | **`estTokens` + `headings` + `section`** | Progressive disclosure | Full facts | Markdown notes | Context rot |
| **Bidirectional Markdown + `[[wikilinks]]`** | **`import-notes` / `export-notes` + `linkedIds`** | No | No | Yes | No |
| **Code-bound staleness detection** | **`related_files` -> `isStale` flag** | No | No | No | No |
| **Deterministic autonomous guardrails** | **Bundled `solo-goal-harness` plugin** | No | No | No | Fragile stop loops |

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

    subgraph Engine["KnowledgeMcp v2.2 (Single Binary)"]
        MCP["9 MCP Tools + 3 Prompts\n+ 2 Resource Templates"]
        SEC["ContentSecurityGuard\n(Secrets + BiDi + Injection)"]
        CACHE["Cross-Process ReadCache\n(SQLite write_gen invalidation)"]
        RRF["Hybrid Search\nFTS5 Trigram + sqlite-vec RRF (k=60)"]
        ONNX["Local ONNX Runtime\nAuto-Tuned CPU Threads ($0)"]
        CLI["CLI: setup --profile · doctor --json\ncollect · import/export-notes · embed"]
    end

    subgraph Storage["~/.knowledge-mcp/knowledge.sqlite (WAL, Schema v1)"]
        DOCS["knowledge_docs\n(stable rid, trailing body_md)\nADRs, Notes, Tech Radar"]
        MEM["agent_memories\n(bitemporal valid_to + decay)\nDecisions, Gotchas, Checkpoints"]
        MD["Markdown Vault\nnotes/*.md <-> [[wikilinks]]"]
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

**Physical Table Isolation:** `knowledge_docs` (curated ADRs, notes, tech radar) and `agent_memories` (working memory, preferences, checkpoints) use completely separate FTS5 and `vec0` tables so ephemeral session notes never pollute technical knowledge search.

---

## Key Features (`v2.2.0`)

- **Shared-Memory Security Guard (`ContentSecurityGuard`) & Personal-Note Protection**
  - Rejects 8 secret classes (AWS, GitHub, Anthropic, OpenAI, Google, Slack, PEM — never echoes matched values), invisible BiDi/zero-width spoofing characters, and strict prompt-injection payloads on `remember`; applies context-scoped secret + BiDi checks on `add_note` (avoiding false positives on security ADRs).
  - Read-time defense-in-depth neutralizes pre-existing/tampered DB rows as `[BLOCKED: ... — inspect or delete via forget('<id>')]` without silently losing visibility.
  - Unscoped hybrid search adds a subtle personal-note tie-break boost (`+0.0005`) so curated ADRs are never drowned out by bulk `hn`/`trend` items.
- **Zero-Dependency Hardware Probe, Embedding Fit Matrix & ONNX Auto-Tuning (`doctor --json`, `setup --profile=auto`)**
  - Pure `.NET 11` hardware detection (CPU cores, `AVX-512`/`AVX-VNNI`/`AVX2`/`NEON`/`ARM64-DP`, OS RAM via `GlobalMemoryStatusEx`/`/proc/meminfo`/cgroup/`GC`, free disk) auto-tunes `IntraOpNumThreads`, `InterOpNumThreads = 1`, and `BatchMaxParallelism` (`KNOWLEDGE_MCP_ONNX_THREADS` override supported).
  - `doctor [--json]` splits **cold load** vs **warm median `✓`** ONNX latency, evaluates a 5-profile **Embedding Fit Matrix** under a conservative sidecar RAM budget (`min(avail * 40%, total * 25%)`), and runs a built-in **Skill Hygiene** scan.
  - `setup --profile=auto` checks disk space and RAM upfront, falling back cleanly to `FTS5-only` on constrained hosts.
- **Cold-Start Resilience, Context Budget & 3 MCP Prompts (Zero Tool Bloat — Still 9 Tools)**
  - `KnowledgeDb` detects orphan `-wal`/`-shm` sidecars before overwriting a missing DB and retries concurrent cold-start `SQLITE_BUSY`/`SQLITE_LOCKED` locks with exponential backoff.
  - `get_project_context(..., max_chars=8000)` enforces priority-ordered response budgeting (`activeCheckpoints` first) while sharing the `ReadCache` entry.
  - Exposes 3 built-in MCP prompts (**`session_bootstrap`**, **`capture_decision`**, **`lean_review`**) and 2 URI resource templates (**`knowledge://item/{id}`**, **`knowledge://context/{project}`**) while keeping **exactly 9 MCP tools**.
- **3-Tier Progressive Disclosure, `detail="compact"`, Bitemporal History & `ReadCache`**
  - `detail="compact"` on search/list tools, `max_chars` (`[500, 32000]`) & `[[wikilinks]]` `linkedIds` on `get_item`, bitemporal archiving (`validTo`, `supersededBy`, `recall(..., include_history=true)`), category-aware recency decay, `related_files` -> live `isStale`, and cross-process `write_gen`-invalidated `ReadCache`.

---

## Measured Performance (`v2.1.0` vs `v2.0.0`)

Measured with `bench/KnowledgeMcp.Bench` (`--docs 1000 --memories 500 --iterations 200 --repeat 3`, real `multilingual-e5-small` ONNX + `sqlite-vec` on Windows x64 CPU):

| Workload (p50 latency) | `v2.0.0` Baseline | `v2.1.0` (Uncached) | `v2.1.0` (`ReadCache`) | Speedup |
| :--- | :---: | :---: | :---: | :---: |
| Repeated hybrid search (`search_tech_radar`) | `12.042 ms` | `2.727 ms` (`4.4x`) | **`0.030 ms`** | **401x** |
| Shared memory search (`recall`) | `6.142 ms` | `1.238 ms` (`5.0x`) | **`0.022 ms`** | **279x** |
| Recent items listing (`get_recent`) | `2.338 ms` | **`0.054 ms`** (`43.3x`) | **`0.024 ms`** | **97x** |
| Session briefing (`get_project_context`) | `0.440 ms` | `0.223 ms` (`2.0x`) | **`0.026 ms`** | **17x** |
| Short 2-char CJK/code query (`LIKE`) | `9.092 ms` | **`2.083 ms`** | — | **4.4x** |
| Warm hybrid search (50 distinct queries) | `25.008 ms` | **`10.930 ms`** | — | **2.3x** |
| Bulk ONNX passage indexing (`200 docs`) | `14.71 docs/s` | **`16.45 docs/s`** | — | **1.12x** |

> 100x+ speedups apply to repeated reads served from cross-process `write_gen`-invalidated `ReadCache`; uncached queries also improve 2x–43x from trailing `body_md` layout, `published_at` indexing, query embedding LRU caching, throttled pruning, and parallel hybrid execution.

---

## Multi-Agent Setup (Manual Reference)

Running `KnowledgeMcp setup` configures detected clients automatically. For manual configuration:

### 1. Claude Code
```bash
claude mcp add -s user knowledge -- ~/.knowledge-mcp/KnowledgeMcp serve --db ~/.knowledge-mcp/knowledge.sqlite

# Optional: install the companion autonomous goal harness & TDD/memory skills
claude plugin marketplace add tjdskaqks/knowledge-mcp
claude plugin install solo-goal-harness@knowledge-mcp-marketplace
```

### 2. OpenAI Codex CLI (`~/.codex/config.toml`)
```toml
[mcp_servers.knowledge]
command = "/Users/<you>/.knowledge-mcp/KnowledgeMcp" # or C:\\Users\\<you>\\.knowledge-mcp\\KnowledgeMcp.exe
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

### Recommended 2-Line Rule (`AGENTS.md` / `CLAUDE.md` / `GEMINI.md`)
```markdown
1. At the start of a session or after compaction, call `knowledge` MCP `get_project_context(project="<repo>")` to restore active checkpoints, decisions, and gotchas.
2. Persist durable `preference`, `decision`, `gotcha`, `handoff`, or `checkpoint` facts via `remember` (1–2 sentences, include `related_files` for code-bound facts).
```

---

## Bundled Universal Goal Harness (`plugins/solo-goal-harness`)

Included in both the repository and every release archive, [`plugins/solo-goal-harness`](plugins/solo-goal-harness/README.md) works across **Antigravity**, **Claude Code**, **Gemini CLI**, and **Codex CLI** from one single plugin layout:

- **4-Agent Native Deterministic Hooks (`scripts/goal_guard.py` v2.2.0)**
  - Supports **Antigravity**, **Claude Code**, **Gemini CLI** (`SessionStart`/`PreCompress`/`BeforeAgent`/`BeforeTool`/`AfterTool`/`AfterAgent` in `hooks/gemini-hooks.json`), and **Codex CLI** (`hooks/codex-hooks.json` with `${PLUGIN_ROOT}`).
  - `SessionStart` + Gemini `PreCompress`->`BeforeAgent`: Injects a deterministic, clock-free `<= 2,048 B` inline `<solo_goal_state>` block (progress, pending slices, last passed `--evidence`, `dirtySinceLastVerify`, and structurally tracked `openErrors`) when a goal is active (completely silent otherwise).
  - `PreToolUse` / `BeforeTool`: Blast-radius firewall, **static secret scan gate** (8 patterns, never echoes matched secrets), outside-workspace write guard, and **anti-test-skip + shell test-bypass flag gate** (`--no-verify`, `git commit -n`, `--skip-tests`, `-DskipTests`, `gradle -x test`).
  - `PostToolUse` + `PreInvocation`: Circuit breaker halting runaway identical failing loops (default: 3), structural `openErrors` auto-resolution on command success, and `dirtySinceLastVerify` tracking.
  - `Stop` / `AfterAgent`: Verifies `.agents/goal-ledger.json`, Git conflict markers, and `verifyCommand` with `ownerSessionId` isolation; explicitly marks `status: "incomplete"` with `unverifiedReason` when continuations exhaust so unfinished runs never look like clean passes.
- **3 Orthogonal Skills**: `goal-harness`, `tdd-slice` (minimal-change ladder + Never-Cut safety invariants + proof-first `[PROVEN]`/`[HYPOTHESIS]` handoff), and `compound-memory` (evidence-only memory + `shortcut:` debt integration).
- **Smart Defaults (`balanced`) + One-Line Policy Tuning**:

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

---

## MCP Tools (9 Tools — Zero Tool Bloat)

### Knowledge & Tech Radar (`knowledge_docs` — 5 tools)
| Tool | Parameters | Description |
| :--- | :--- | :--- |
| `search_tech_radar` | `query`, `kind?`, `limit=5` (max 10), `detail="standard"\|"compact"` | Hybrid FTS5 + `sqlite-vec` RRF search returning summaries (`<= 240` chars, or `120` chars in `compact`), `estTokens`, and `headings` previews |
| `get_item` | `id`, `section?`, `max_chars=32000` | Returns full body (clamped `[500, 32000]`) or a single `##`/`###` section, `headings`, tags, URL, and `[[wikilink]]` `linkedIds` |
| `get_recent` | `kind?`, `since_days=7`, `limit=10`, `detail="standard"\|"compact"` | Lists recently collected/added summaries newest-first with `estTokens` & `headings` |
| `get_architecture_note` | `topic`, `limit=5`, `detail="standard"\|"compact"` | Hybrid search scoped to personal ADR / troubleshooting notes (`kind='note'`) |
| `add_note` | `title`, `body_md`, `tags?` | Stores long-form Markdown ADRs/runbooks (deterministic slug ID) and updates vector index |

### Multi-Agent Shared Memory (`agent_memories` — 4 tools)
| Tool | Parameters | Description |
| :--- | :--- | :--- |
| `remember` | `fact`, `category`, `project?`, `supersede_id?`, `ttl_days?`, `slot?`, `related_files?` | Stores concise durable facts (<= 500 chars) with local vector deduplication, bitemporal history archiving on `supersede_id`/non-checkpoint `slot` overwrites, and `related_files` staleness tracking |
| `recall` | `query`, `project?`, `category?`, `limit=5`, `include_history=false` | Hybrid RRF memory search (`project` + `global`) with category-aware recency decay, `isStale` freshness flags, and optional archived history (`include_history=true`) |
| `get_project_context` | `project`, `limit_per_section=5`, `max_chars=8000` | One-shot session briefing within `[1000, 32000]` char budget: `activeCheckpoints` first, then handoffs/todos, decisions/gotchas, global preferences |
| `forget` | `id` | Permanently deletes a memory or checkpoint from SQLite and `vec0` immediately |

### MCP Prompts & Resource Templates (0 Extra Tools)
- **Prompts**: `session_bootstrap(project)` · `capture_decision(project, summary, related_files?)` · `lean_review(project, scope?)`
- **Resource Templates**: `knowledge://item/{id}` (`text/markdown`) · `knowledge://context/{project}` (`application/json`)

---

## Local ONNX Embedding Models Comparison

`LocalOnnxEmbeddingProvider` defaults to **`multilingual-e5-small`** for fast CPU startup and low memory footprint. Swap `IEmbeddingProvider` and run `KnowledgeMcp embed --reindex` for heavier workloads:

| Model | Size (Quantized) | Multilingual & Code Quality | Local CPU Load | Best For |
| :--- | :--- | :---: | :---: | :--- |
| **`multilingual-e5-small`** *(Default)* | 118M (~123 MB, 384d) | Good (ideal FTS5 companion) | **Very Low** (~12s / 100 docs) | Standard laptops · 100–5,000 personal notes & memories |
| **`EmbeddingGemma-300M`** *(Google)* | ~300M (~200–300 MB) | **High** (Matryoshka 768->384/256d) | Low–Medium | Next-gen lightweight upgrade with Matryoshka truncation |
| **`Qwen3-Embedding-0.6B`** | ~600M (~500 MB+, ~1.2 GB RAM) | **Top-tier** (32K context) | Medium (fast on Apple Silicon) | Large multi-thousand document corpora |
| **`BGE-M3`** | 568M (~1.1 GB) | High | High | Dense + Sparse + ColBERT multi-representation pipelines |

---

## CLI Commands & Building from Source

```bash
KnowledgeMcp setup [--profile auto|fts5|e5-small] [--skip-model] [--force-model] [--no-plugin] [--dry-run] [--clients=...] [--ram-mb <MB>]
KnowledgeMcp doctor [--db <path>] [--json] [--ram-mb <MB>]
KnowledgeMcp serve [--db <path>]
KnowledgeMcp collect [--db <path>]
KnowledgeMcp import-notes <dir> [--db <path>]
KnowledgeMcp export-notes <out-dir> [--db <path>] [--notes-only]
KnowledgeMcp embed [--db <path>] [--reindex]

# Run all 67 .NET tests + 21 plugin tests = 88 tests
dotnet test KnowledgeMcp.sln
python -m unittest discover -s plugins/solo-goal-harness/scripts -p "test_*.py" -v

# Run local performance benchmark harness (synthetic temp DB)
dotnet run -c Release --project bench/KnowledgeMcp.Bench -- --docs 1000 --memories 500 --iterations 200 --repeat 3
```

### Supported Prebuilt Platforms
- **Windows x64** (`win-x64`, `vec0.dll`)
- **macOS Apple Silicon** (`osx-arm64`, `vec0.dylib`, ad-hoc signed)
- **Linux x64** (`linux-x64`, `vec0.so`)
- **Linux ARM64** (`linux-arm64`, `vec0.so`)

---

## Changelog

### `v2.2.0` — Content Security Guard, Hardware Fit Matrix (`doctor --json`), Cold-Start Resilience & Proof-Driven Harness
- **Memory & Note Security Guard (`ContentSecurityGuard`)**: Rejects 8 secret classes (never echoing secrets), invisible BiDi/zero-width spoofing characters, and strict prompt-injection payloads on `remember`; applies context-scoped secret + BiDi validation on `add_note`; neutralizes tampered/legacy DB rows at read time as `[BLOCKED: ... — forget('<id>')]`. Added subtle personal-note tie-break boost (`+0.0005`) in unscoped hybrid search.
- **Zero-Dependency Hardware Probe, Embedding Fit Matrix & ONNX Auto-Tuning**: Added pure `.NET 11` `HardwareProbe` (CPU cores, `AVX-512`/`AVX-VNNI`/`AVX2`/`NEON`/`ARM64-DP`, cross-OS RAM + Linux cgroup v2, disk free), auto-tuned `IntraOpNumThreads`/`InterOpNumThreads=1`/`BatchMaxParallelism` (`KNOWLEDGE_MCP_ONNX_THREADS` override), `doctor [--json] [--ram-mb]` with split cold vs warm `✓` median latency, 5-profile conservative sidecar Embedding Fit Matrix, built-in `SkillHygieneScanner`, and `setup --profile=auto` low-RAM/disk guardrails.
- **SQLite Cold-Start Guard, Context Char Budget & `lean_review` Prompt**: Added orphan `-wal`/`-shm` sidecar protection and bounded `SQLITE_BUSY`/`SQLITE_LOCKED` cold-start retries in `KnowledgeDb`, priority-ordered `get_project_context(..., max_chars=8000)` sharing `ReadCache`, evidence-only `capture_decision`, and 3rd MCP prompt `lean_review` (still **exactly 9 MCP tools**).
- **`solo-goal-harness v2.2.0`**: Fixed shell test-bypass gap (`--no-verify`, `git commit -n`, `--skip-tests`, `-DskipTests`, `gradle -x test`), added explicit `status: "incomplete"` with `unverifiedReason` when `Stop` continuations exhaust, upgraded compaction recovery to a deterministic clock-free `<= 2,048 B` inline `<solo_goal_state>` block with structural `openErrors` auto-resolution, `dirtySinceLastVerify`, `pass-slice --evidence`, fail-open `hook-errors.log`, and Gemini CLI `PreCompress`->`BeforeAgent` 2-stage recovery. Upgraded `tdd-slice`, `compound-memory`, `goal-harness`, `AGENTS.md`, and `GEMINI.md` with minimal-change ladder, Never-Cut safety invariants, and `[PROVEN]`/`[HYPOTHESIS]` discipline (**88/88 tests**: 67 `.NET` + 21 `Python`).

### `v2.1.0` — Schema v1 Storage Perf, Cross-Process Cache, Bitemporal Memory, MCP Prompts/Resources & 4-Agent Secret Scan
- **Schema v1 Migration & Storage Performance (`PRAGMA user_version = 1`)**: Automatic online SQLite backup (`<db>.pre-schema-v1.bak`), `VACUUM`-safe `rid INTEGER PRIMARY KEY`, trailing `body_md` column order (eliminates overflow-page walks on summary reads), `idx_knowledge_docs_published` index, `PRAGMA cache_size`/`mmap_size`/`temp_store` tuning, and `kv_meta(write_gen)` triggers. Speeds up uncached `get_recent` by **43.3x** (`2.34 ms -> 0.054 ms`) and `recall` by **5.0x**.
- **Cross-Process Invalidated `ReadCache` & ONNX Engine Optimizations**: Added `write_gen`-backed `ReadCache` with live `isStale` refresh (cutting repeated `search_tech_radar` to **0.030 ms, 401x** and `recall` to **0.022 ms, 279x**), query embedding LRU cache (256 entries), background ONNX warm-up in `serve`, `Span<float>` mean pooling, parallel unpadded passage indexing (`cosine = 1.0`), throttled expiry pruning, and parallel hybrid search.
- **Bitemporal Memory History, Category-Aware Decay & Null Omission**: `supersede_id` and non-checkpoint `slot` overwrites archive old rows (`validTo`, `supersededBy`) queryable via `recall(..., include_history=true)`; RRF scoring adds category-aware recency decay (`handoff`/`todo`/`checkpoint` 7d, `gotcha` 90d, `decision` 180d, `preference` no decay); `WhenWritingNull` omits null JSON properties.
- **Compact Responses, `max_chars`, MCP Prompts & Resource Templates**: Added `detail="compact"` on search/list tools, `max_chars` (`[500, 32000]`) on `get_item`, 2 MCP prompts (`session_bootstrap`, `capture_decision`), and 2 resource templates (`knowledge://item/{id}`, `knowledge://context/{project}`) while preserving **exactly 9 MCP tools**.
- **`solo-goal-harness v2.1.0`**: Added 8-pattern static secret scan gate (`secretScanInteractive` / `secretScanInGoal`, never echoes matched secrets), verified native Gemini CLI (`hooks/gemini-hooks.json`) and Codex CLI (`hooks/codex-hooks.json`) hook adapters, unified `AppInfo.Version` & `RankFusion`, and expanded automated test coverage to **72 tests** (55 `.NET` + 17 `Python`).

### `v2.0.0` — Zero-Friction Onboarding, Freshness & Universal Multi-Agent Harness
- **1-Command Install & Self-Diagnostics**: Added `KnowledgeMcp setup` (SHA-256 verified ONNX download, idempotent MCP client mergers for Antigravity/Claude/Codex/Gemini with `.bak` backups), `KnowledgeMcp doctor`, `scripts/install.sh`, and `scripts/install.ps1`.
- **Token-Budget Telemetry & `[[wikilink]]` Graph**: Added `estTokens` and `headings` previews to search/list summaries (`KnowledgeSummary`) and `linkedIds` extraction (code-fence safe) to `get_item` — keeping exactly **9 MCP tools** (zero tool bloat).
- **Code-Bound Staleness Detection**: Added zero-downtime `related_files` migration on `agent_memories` with automatic `isStale` detection in `recall` and `get_project_context`.
- **Bidirectional Markdown Export**: Added `KnowledgeMcp export-notes <out-dir> [--notes-only]` (YAML frontmatter notes + per-project memory Markdown).
- **Universal `solo-goal-harness v2.0.0`**: Upgraded `goal_guard.py` for dual Antigravity + Claude Code hook contracts, added compaction-proof `SessionStart` recovery, fixed subagent stop-hook traps via `ownerSessionId`, bundled `tdd-slice` & `compound-memory` skills, and added Claude Code marketplace (`.claude-plugin/marketplace.json`), Gemini CLI (`gemini-extension.json`), and Codex CLI (`.codex-plugin/plugin.json`) manifests.
- **CI, Linux ARM64 & Bilingual Docs**: Added cross-OS GitHub Actions CI (`ubuntu-latest`, `macos-15`, `windows-latest`), `linux-arm64` release builds, English-first `README.md` + Korean `README.ko.md` (57 total automated tests: 43 .NET + 14 Python).

### `v1.2.0` — Autonomous `/goal` Checkpoint Slots & Solo Goal Harness
- Added `checkpoint` category (7-day TTL) and atomic `slot` overwrite on `remember`, `activeCheckpoints` section in `get_project_context`, Poka-Yoke pre-embedding validation, and initial `plugins/solo-goal-harness`.

### `v1.1.0` — OpenMemory-Lite Multi-Agent Shared Memory
- Added `remember`, `recall`, `get_project_context`, and `forget` on physically isolated SQLite FTS5/`vec0` tables with local ONNX deduplication, conflict hints, and 14-day TTL auto-cleanup.

### `v1.0.0` — Initial Release
- `.NET 11` single-binary STDIO MCP server with 5 knowledge & tech radar tools, hybrid FTS5 + `sqlite-vec` + local ONNX RRF search, 3 collectors, and Markdown note importer.

---

## License

[MIT](LICENSE)
