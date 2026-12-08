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

# Check DB, sqlite-vec, ONNX latency, and detected MCP clients anytime
~/.knowledge-mcp/KnowledgeMcp doctor
```
</details>

---

## Why KnowledgeMcp? (Comparison)

KnowledgeMcp combines the best ideas from top open-source agent memory MCPs and autonomous harnesses while removing their operational friction:

| Capability | **KnowledgeMcp `v2.0`** | `claude-mem` | `OpenMemory` / `Mem0` | `Basic Memory` | Raw `/goal` / Ralph Loops |
| :--- | :---: | :---: | :---: | :---: | :---: |
| **Runtime footprint** | **1 binary (.NET 11) + 1 SQLite file** | Node + SQLite + Chroma | Python + Docker + Qdrant/Postgres | Python + SQLite + Markdown | Prompt-only / shell loop |
| **Extra LLM cost for memory** | **$0** (host agent + local ONNX) | Extra API calls | Extra API calls per turn | $0 | Unbounded retry burn |
| **Cross-agent shared memory** | **Claude + Codex + Gemini + Antigravity** | Claude-focused | API-centric | MCP clients | Single harness |
| **Hybrid search (FTS5 + Vector + RRF)** | **Yes** (`trigram` + `sqlite-vec` + E5) | Yes | Vector-heavy | FTS + graph | No |
| **Token-budget telemetry & 3-tier read** | **`est_tokens` + `headings` + `section`** | Progressive disclosure | Full facts | Markdown notes | Context rot |
| **Bidirectional Markdown + `[[wikilinks]]`** | **`import-notes` / `export-notes` + `linked_ids`** | No | No | Yes | No |
| **Code-bound staleness detection** | **`related_files` -> `is_stale` flag** | No | No | No | No |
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

    subgraph Engine["KnowledgeMcp v2.0 (Single Binary)"]
        MCP["9 MCP Tools\n(Zero Tool Bloat)"]
        RRF["Hybrid Search\nFTS5 Trigram + sqlite-vec RRF (k=60)"]
        ONNX["Local ONNX Runtime\nmultilingual-e5-small (384d, $0)"]
        CLI["CLI: setup · doctor · collect\nimport-notes · export-notes · embed"]
    end

    subgraph Storage["~/.knowledge-mcp/knowledge.sqlite (WAL)"]
        DOCS["knowledge_docs\n(+ FTS5 + vec0)\nADRs, Notes, Tech Radar"]
        MEM["agent_memories\n(+ FTS5 + vec0)\nDecisions, Gotchas, Checkpoints"]
        MD["Markdown Vault\nnotes/*.md <-> [[wikilinks]]"]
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

**Physical Table Isolation:** `knowledge_docs` (curated ADRs, notes, tech radar) and `agent_memories` (working memory, preferences, checkpoints) use completely separate FTS5 and `vec0` tables so ephemeral session notes never pollute technical knowledge search.

---

## Key Features (`v2.0.0`)

- **3-Tier Progressive Disclosure & Token Telemetry**
  - Search tools return concise summaries (<= 240 chars) plus **`est_tokens`** and **`headings`** previews so agents inspect cost and structure before reading full bodies.
  - `get_item(id, section?)` fetches only the requested `##`/`###` section (32,000-char hard cap) and returns **`linked_ids`** parsed from `[[wikilinks]]` (code fences ignored).
- **Zero-Cost Multi-Agent Memory (`OpenMemory-Lite`)**
  - Local ONNX cosine deduplication (`distance < 0.08` auto-merges in place; `0.08..0.22` returns `conflict_hint` + `supersede_id` guidance) with **zero extra LLM calls**.
  - **Code-Bound Freshness Tracking:** Pass `related_files` to `remember(...)`; `recall` and `get_project_context` automatically flag `is_stale: true` if any referenced file was modified after `updated_at`.
  - **Atomic Checkpoint Slots:** `remember(..., category="checkpoint", slot="active-goal")` overwrites a single deterministic slot (`mem:{project}:checkpoint:active-goal`) with 7-day TTL.
  - **One-Shot Session Briefing:** `get_project_context(project)` restores `activeCheckpoints`, global preferences, active handoffs/todos, and project decisions/gotchas in a single call.
- **Bidirectional Plain-Text Markdown Vault**
  - `KnowledgeMcp import-notes <dir>` imports Markdown ADRs recursively; `KnowledgeMcp export-notes <out-dir> [--notes-only]` exports notes (with YAML frontmatter) and active memories back to human-readable Markdown so you never suffer database lock-in.
- **Zero-Friction Setup & Diagnostics**
  - `KnowledgeMcp setup` downloads & SHA-256-verifies ONNX weights, idempotently merges MCP configs for Antigravity, Claude Code, Codex CLI, and Gemini CLI (preserving existing settings with `.bak` backups), and installs `solo-goal-harness`.
  - `KnowledgeMcp doctor` validates SQLite WAL, `sqlite-vec` native extension, ONNX embedding latency (ms), and configured clients.
- **Multilingual / CJK Native**
  - SQLite FTS5 `trigram` + parameterized `LIKE` fallback for 1–2 char CJK/short queries (`AI`, `C#`, `한글`), `multilingual-e5-small` embeddings, and `UnsafeRelaxedJsonEscaping` (removes `\uXXXX` escaping for ~70% CJK token savings).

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

- **Dual-Harness Deterministic Hooks (`scripts/goal_guard.py`)**
  - `SessionStart`: Injects a lightweight `.agents/goal-ledger.json` pointer on compaction/resume when a goal is active (completely silent otherwise).
  - `PreToolUse`: Blast-radius firewall (`git reset --hard`, `rm -rf /`, `git push --force`), outside-workspace write guard, and anti-test-skip gate (`--no-verify`, `--skip-tests`, `.skip`, `Skip =`).
  - `PostToolUse` + `PreInvocation`: Circuit breaker halting runaway identical failing loops (default: 3).
  - `Stop`: Verifies `.agents/goal-ledger.json`, checks Git conflict markers, runs `verifyCommand`, and respects `ownerSessionId` so helper subagents are never trapped.
- **3 Orthogonal Skills**: `goal-harness`, `tdd-slice`, and `compound-memory`.
- **Smart Defaults (`balanced`) + One-Line Policy Tuning**:

| Policy Key | `balanced` (Default) | `strict` | `permissive` |
| :--- | :---: | :---: | :---: |
| `destructiveInteractive` | `force_ask` / `ask` | `deny` | `force_ask` / `ask` |
| `destructiveGoal` | `deny` | `deny` | `force_ask` / `ask` |
| `outsideWriteInteractive` | `allow` | `force_ask` / `ask` | `allow` |
| `outsideWriteGoal` | `force_ask` / `ask` | `deny` | `allow` |
| `antiTestSkip` | `true` | `true` | `false` |
| `runVerifyOnStop` | `true` | `true` | `false` |
| `maxIdenticalFailures` | `3` | `3` | `5` |

```bash
python plugins/solo-goal-harness/scripts/goal_guard.py config --show
python plugins/solo-goal-harness/scripts/goal_guard.py config --preset strict
```

---

## MCP Tools (9 Tools — Zero Tool Bloat)

### Knowledge & Tech Radar (`knowledge_docs` — 5 tools)
| Tool | Parameters | Description |
| :--- | :--- | :--- |
| `search_tech_radar` | `query`, `kind?`, `limit=5` (max 10) | Hybrid FTS5 + `sqlite-vec` RRF search returning summaries (<= 240 chars), `est_tokens`, and `headings` previews |
| `get_item` | `id`, `section?` | Returns full body (32k cap) or a single `##`/`###` section, `headings`, tags, URL, and `[[wikilink]]` `linked_ids` |
| `get_recent` | `kind?`, `since_days=7`, `limit=10` | Lists recently collected/added summaries newest-first with `est_tokens` & `headings` |
| `get_architecture_note` | `topic`, `limit=5` | Hybrid search scoped to personal ADR / troubleshooting notes (`kind='note'`) |
| `add_note` | `title`, `body_md`, `tags?` | Stores long-form Markdown ADRs/runbooks (deterministic slug ID) and updates vector index |

### Multi-Agent Shared Memory (`agent_memories` — 4 tools)
| Tool | Parameters | Description |
| :--- | :--- | :--- |
| `remember` | `fact`, `category`, `project?`, `supersede_id?`, `ttl_days?`, `slot?`, `related_files?` | Stores concise durable facts (<= 500 chars) with local vector deduplication, conflict hints, atomic `slot` overwrite, and `related_files` staleness tracking |
| `recall` | `query`, `project?`, `category?`, `limit=5` | Hybrid RRF memory search (`project` + `global`) with `is_stale` freshness flags |
| `get_project_context` | `project`, `limit_per_section=5` | One-shot session briefing: `activeCheckpoints`, global preferences, active handoffs/todos, decisions, gotchas |
| `forget` | `id` | Deletes a memory or checkpoint from SQLite and `vec0` immediately |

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
KnowledgeMcp setup [--skip-model] [--force-model] [--no-plugin] [--dry-run] [--clients=...]
KnowledgeMcp doctor [--db <path>]
KnowledgeMcp serve [--db <path>]
KnowledgeMcp collect [--db <path>]
KnowledgeMcp import-notes <dir> [--db <path>]
KnowledgeMcp export-notes <out-dir> [--db <path>] [--notes-only]
KnowledgeMcp embed [--db <path>] [--reindex]

# Run all 43 .NET tests + 14 plugin tests
dotnet test KnowledgeMcp.sln
python -m unittest discover -s plugins/solo-goal-harness/scripts -p "test_*.py" -v
```

### Supported Prebuilt Platforms
- **Windows x64** (`win-x64`, `vec0.dll`)
- **macOS Apple Silicon** (`osx-arm64`, `vec0.dylib`, ad-hoc signed)
- **Linux x64** (`linux-x64`, `vec0.so`)
- **Linux ARM64** (`linux-arm64`, `vec0.so`)

---

## Changelog

### `v2.0.0` — Zero-Friction Onboarding, Freshness & Universal Multi-Agent Harness
- **1-Command Install & Self-Diagnostics**: Added `KnowledgeMcp setup` (SHA-256 verified ONNX download, idempotent MCP client mergers for Antigravity/Claude/Codex/Gemini with `.bak` backups), `KnowledgeMcp doctor`, `scripts/install.sh`, and `scripts/install.ps1`.
- **Token-Budget Telemetry & `[[wikilink]]` Graph**: Added `est_tokens` and `headings` previews to search/list summaries (`KnowledgeSummary`) and `linked_ids` extraction (code-fence safe) to `get_item` — keeping exactly **9 MCP tools** (zero tool bloat).
- **Code-Bound Staleness Detection**: Added zero-downtime `related_files` migration on `agent_memories` with automatic `is_stale` detection in `recall` and `get_project_context`.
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
