# Product Marketing Single Source of Truth — `KnowledgeMcp` & `Solo Goal Harness`

> Positioning, proof points, competitive differentiation, and brand trade-offs for `tjdskaqks/knowledge-mcp`. Keep `README.md`, `README.ko.md`, release notes, and GitHub metadata aligned with this file.

---

## 1. Product Overview

- **One-line description:** A `$0/mo`, single-binary local memory and knowledge MCP server (SQLite WAL + FTS5 trigram + `sqlite-vec` + local quantized ONNX) bundled with a 4-agent deterministic `/goal` safety harness.
- **Category:** Local-first AI Coding Agent Memory & Context Management (Model Context Protocol / MCP).
- **License & Business Model:** 100% open-source MIT license, `$0/mo` self-hosted local execution, zero telemetry, zero hosted gateway or paid cloud sync upsell.

---

## 2. Target Audience & Jobs-To-Be-Done (JTBD)

- **Primary Audience:** Solo fullstack/backend engineers and AI-native developers who switch between **Claude Code**, **OpenAI Codex CLI**, **Gemini CLI**, and **Antigravity** on the same repositories.
- **Core Jobs Users Hire `KnowledgeMcp` For:**
  1. **Cross-agent continuity:** Restore active checkpoints, architectural decisions, and platform gotchas in one call when starting a new session, compacting context, or switching coding agents.
  2. **Token-minimal retrieval:** Find the exact section or matching excerpts of a 20 KB spec/ADR or chronological decision timeline without dumping raw logs into the context window.
  3. **Leak-proof local privacy:** Persist durable developer knowledge while blocking secrets, `<private>` blocks, prompt-injection payloads, and outbound telemetry deterministically.
  4. **Safe autonomous execution:** Run unattended multi-slice `/goal` loops without test-skipping, destructive git commands, poisoned `verifyCommand` execution, or silent false completions.

---

## 3. Problems & Pain Points (Before State)

- **Multi-agent amnesia:** Decisions made in Claude Code disappear when you switch to Codex CLI, Gemini CLI, or Antigravity — forcing you to re-explain architecture, constraints, and past bug dead-ends every day.
- **Hidden LLM & ops tax:** Popular memory servers run Docker, Qdrant/Chroma/Postgres, or Python/Node daemons and fire background LLM extraction calls on every turn, multiplying monthly token spend and cold-start friction.
- **Context bloat & token burn:** Dumping entire Markdown files or uncurated session transcripts fills the context window fast and triggers premature compaction.
- **Security blind spots in shared memory:** Shared memory injected at session start is a high-value prompt-injection and credential-leak target; untrusted repo configs can also smuggle malicious shell commands into stop hooks.

---

## 4. Competitive Landscape

| Alternative | Strength | Concrete Gap `KnowledgeMcp` Closes |
| :--- | :--- | :--- |
| **`claude-mem`** | Automatic session capture, 3-layer progressive disclosure (`search` -> `timeline` -> details), `<private>` tags | Requires Node + SQLite + Chroma + extra background LLM calls; primarily Claude-centric. `KnowledgeMcp` brings 3-layer disclosure (`around_id` timeline) and `<private>` pre-embedding redaction into 1 `.NET 11` binary at `$0` extra LLM cost across 4 agents. |
| **`context-mode`** | Aggressive output compression, query-aware FTS5 snippets, priority-weighted `<= 2,048 B` compaction recovery, CI zero-telemetry test | ELv2 source-available license, Node 24 + Git Bash dependency, `ctx_execute` proxy expands command-injection surface, lacks semantic embeddings. `KnowledgeMcp` pairs query-focused `get_item(query)` + CI zero-telemetry audit + priority `<= 2,048 B` recovery with hybrid ONNX vectors under MIT. |
| **`OpenMemory` / `Mem0`** | Managed semantic memory APIs and hosted graphs | Heavy Python + Docker + vector DB infrastructure and per-turn LLM extraction fees. `KnowledgeMcp` runs in 1 SQLite WAL file + local CPU ONNX at `$0/mo`. |
| **`Basic Memory`** | Plain-text Markdown vault and `[[wikilinks]]` | Python runtime, lacks local hybrid vector dedup, `related_files` code staleness tracking, and deterministic `/goal` safety hooks. `KnowledgeMcp` supports bidirectional Markdown export/import + `[[wikilinks]]` alongside hybrid search and hooks. |
| **Raw `/goal` / Ralph loops** | Simple prompt-only autonomy | Prone to false completion, `--no-verify` test cheating, runaway retry loops, and subagent traps. `solo-goal-harness` enforces deterministic Python hooks across 4 agents. |

---

## 5. Differentiation & Measured Proof Points

Every claim below is falsifiable and verified in code/CI/benchmarks:

1. **Speed (Measured in `v2.6.0` on Windows x64 `i7-1360P` CPU, 1,000 docs + 500 memories, real `multilingual-e5-small` ONNX + `sqlite-vec`):**
   - Repeated hybrid search (`ReadCache`): **`0.004 ms` (`4 µs`) p50 (`3,010x` vs `v2.0.0`)**
   - Repeated memory recall (`ReadCache`): **`0.005 ms` (`5 µs`) p50 (`1,228x` vs `v2.0.0`)**
   - Uncached recent listing (`get_recent`): **`0.040 ms` p50 (`58.5x` vs `v2.0.0`)**
   - Uncached session briefing (`get_project_context`, single `UNION ALL` SQL): **`0.328 ms` p50 (`0.006 ms` cached)**
   - Uncached warm hybrid search (50 distinct queries): **`2.510 ms` p50 (`10.0x` vs `v2.0.0`)**
   - SQLite connection open (`open_connection`): **`0.1 µs` p50 (`215x` vs `v2.1.0`)**
   - Warm local CPU ONNX inference: **`✓ 3.4 ms` `doctor` median** (`3.803 ms` bench, 16-core AVX-VNNI host)
   - Opt-in on-device session summarization (`ollama` + `qwen3.5:4b --think=false`, 3.3 GB): **`9.8 s` warm / `21.2 s` cold** on laptop CPU (`i7-1360P`, 32 GB RAM, no NVIDIA GPU) at `$0` cloud cost
   - Table-scoped `doc_write_gen` / `mem_write_gen` isolation: calling `remember()` no longer invalidates `knowledge_docs` `ReadCache` or reloads the document SIMD vector snapshot.
2. **Token Efficiency:**
   - **Exactly 9 MCP tools** (`StdioServerEndToEndTests.cs` enforces the fixed 9-tool surface) + static `knowledge://stats` resource tracking cache hit rate & estimated tokens saved.
   - 3-layer + single-round-trip workflow: `queries[]` multi-query fusion -> `recall(around_id="auto")` 1-hop timeline -> batch `get_item(ids, section | from_line | query)` smart extraction + `backlinks` (**>80% char reduction** verified on 10 KB+ docs).
3. **Verifiable Security & Privacy (`SECURITY.md`):**
   - **CI-enforced zero telemetry** (`SecurityEnforcementTests.cs` statically audits `src/KnowledgeMcp` and `goal_guard.py` on every push across Linux, macOS, and Windows).
   - **12 secret patterns** (AWS, GitHub Classic/PAT, Anthropic, OpenAI, Google, Slack, PEM, Stripe, HuggingFace, npm, DB URI with password — never echoed), **`<private>` pre-embedding redaction** (fail-closed if unclosed), BiDi/prompt-injection write rejection + read-time `[BLOCKED]` neutralization, `0600` Unix DB permissions, and untrusted-repo `verifyCommand` injection firewall.
4. **Zero-Friction Setup & Automated Verification:**
   - 1-line installer (`install.sh` / `install.ps1`), SHA-256 verified ONNX download, automatic `.bak` config backups, hardware-aware `doctor --json` + `setup --profile=auto`, and automatic local Ollama detection (`Local LLM : READY`).
   - **146 automated tests** (`107 .NET` + `39 Python`) running on 3-OS GitHub Actions CI + 4-OS prebuilt single-file releases (`win-x64`, `osx-arm64`, `linux-x64`, `linux-arm64`).
   - **Local Multimodal Ingestion (`v2.7.0`, Zero Tool Bloat & Zero-LLM Ready):** `KnowledgeMcp import <file-or-dir> [--ocr | --vision]` converts `.md`, `.txt`, `.pdf` (including automatic scanned-PDF OCR), `.xlsx`, `.csv`/`.tsv`, `.docx`, `.pptx`, `.svg`, and images (3-OS zero-LLM OS OCR: Windows WinRT ~0.5s / macOS Apple Vision / Linux `tesseract`, plus optional loopback Ollama Vision) into structured Markdown (`## Page N`, `## Sheet:`, `## Slide N`, `## Extracted Text`) without adding a 10th MCP tool, binary BLOBs, or cloud dependencies — hardened against XXE, ZIP bombs, path traversal, command injection, secrets, and prompt-injected screenshots.

---

## 6. Objections & Anti-Personas

- **Top 3 User Hesitations & Direct Answers:**
  1. *"Will installing this break my existing Claude / Codex / Gemini config?"* -> `setup` backs up every config file to `.bak` before merging, supports `--dry-run`, and never touches unrelated MCP servers.
  2. *"Will local ONNX eat my laptop RAM?"* -> `doctor` probes host RAM/SIMD under a conservative sidecar budget (`min(40% avail, 25% total)`), auto-tunes CPU threads, and `setup --profile=auto` switches to zero-model `FTS5-only` (~25 MB RSS) on constrained machines.
  3. *"Can an untrusted repo hijack my memory or stop hook?"* -> `ContentSecurityGuard` blocks prompt injections/secrets on write and neutralizes tampered rows on read; `goal_guard.py` blocks destructive/network/substitution `verifyCommand` payloads before execution.
- **Anti-Personas (Who This Is NOT For):**
  - Enterprise teams needing centralized cloud SaaS multi-tenant RBAC, hosted team analytics dashboards, or multi-million-document distributed vector clusters.
  - Users looking for a full browser-driven penetration testing suite (use dedicated tools like `shannon` separately in disposable staging).

---

## 7. Switching Dynamics (JTBD 4 Forces)

- **Push (away from status quo):** Re-explaining project context across Claude/Codex/Gemini sessions, surprise background LLM extraction costs, Docker/Chroma maintenance, and accidental credential/prompt-injection leaks.
- **Pull (toward `KnowledgeMcp`):** One 30-second install, single SQLite file shared live across all 4 agents, `0.03 ms` cached lookup, verifiable zero-telemetry security, and built-in `/goal` guardrails.
- **Habit (inertia):** Sticking to manual `CLAUDE.md`/`AGENTS.md` edits or single-agent plugins. Lowered via 1-line `setup` + bidirectional `import-notes`/`export-notes` Markdown vault (zero lock-in).
- **Anxiety (fear of switching):** Config corruption, model download size (123 MB), or opaque binary behavior. Eliminated via `--dry-run`, `.bak` backups, `--skip-model`/`--profile=auto`, SHA-256 verification, and MIT open source + CI audit.

---

## 8. Customer Language vs. Internal Jargon

- **Use in Primary Copy (User Outcomes):**
  - "Share local memory across Claude Code, Codex, Gemini CLI & Antigravity"
  - "One SQLite file, $0/mo, zero extra LLM calls"
  - "Wrap sensitive text in `<private>` so it never touches embeddings or disk"
  - "Fetch only the matching excerpts instead of a 20 KB spec"
- **Move to Technical/Developer Sections (Avoid in Hero):**
  - `PRAGMA user_version`, `write_gen` triggers, `ORT_SEQUENTIAL`, `DynamicQuantizeLinear`, `RRF k=60`, `kv_meta`, `rid INTEGER PRIMARY KEY`.

---

## 9. Brand Values — With "What It Costs Us"

1. **Zero Tool Bloat (Fixed 9 MCP Tools)**
   - *What it costs us:* We cannot ship separate marketing-friendly tool names for `timeline`, `extract_snippets`, or `compact_search`; every capability must fit cleanly as an optional parameter or prompt.
   - *Enforced by:* `tests/KnowledgeMcp.Tests/StdioServerEndToEndTests.cs` (`Assert.Equal` exact 9 tool names).
2. **Zero Cloud LLM Tax (`$0/mo` Local-Only)**
   - *What it costs us:* Default mode runs with zero background LLM calls; optional auto-summarization runs strictly on a local loopback-only `ollama` CLI model (`qwen3.5:4b --think=false`, off by default) instead of calling paid cloud APIs.
   - *Enforced by:* `tests/KnowledgeMcp.Tests/SecurityEnforcementTests.cs` (`ZeroTelemetry_StaticNetworkAudit` + `GoalGuardPython_HasZeroNetworkImports` + `RunServeAsync` zero `HttpClient` check).
3. **Verifiable Security Over Convenience**
   - *What it costs us:* Strict write rejections on secrets/BiDi/injections and refusing unsafe `verifyCommand` strings in untrusted repos add friction when users intentionally test dummy keys unless wrapped or overridden.
   - *Enforced by:* `src/KnowledgeMcp/Security/ContentSecurityGuard.cs`, `plugins/solo-goal-harness/scripts/goal_guard.py`, `SECURITY.md`, and `SecurityEnforcementTests.cs`.
4. **Honest Numbers Over Hype**
   - *What it costs us:* We clearly separate `779x–4,014x` cached `ReadCache` speedups from `2.2x–57.0x` uncached speedups, and mark unmeasured future ONNX profiles with `~` estimates instead of `✓` measured latencies.
   - *Enforced by:* `bench/KnowledgeMcp.Bench/Program.cs` and `src/KnowledgeMcp/Diagnostics/HardwareProbe.cs`.
