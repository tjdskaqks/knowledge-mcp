# Security Policy (`KnowledgeMcp` & `Solo Goal Harness`)

## Security Architecture & Guarantees

`KnowledgeMcp` is designed as a **100% local, zero-telemetry** memory and knowledge server shared across multiple AI coding agents. Security is enforced deterministically in code and verified in CI on every commit:

1. **CI-Enforced Zero Telemetry (`SecurityEnforcementTests.cs`)**
   - Automated static source audits run in CI (`ubuntu-latest`, `macos-latest`, `windows-latest`) to verify that `KnowledgeMcp serve` (the MCP server process) and `plugins/solo-goal-harness/scripts/goal_guard.py` contain **zero outbound network imports or calls**.
   - Only 5 explicit allowlisted files perform network I/O, strictly during user-invoked CLI commands (`setup` downloading SHA-256-verified HuggingFace ONNX weights over validated HTTPS, and `collect` querying HN/GitHub APIs).
2. **`<private>` Pre-Embedding Redaction & Ephemeral Context Stripping**
   - Content wrapped in `<private>...</private>` (case-insensitive, multiline, fail-closed if unclosed) is replaced with `[REDACTED]` **before** ONNX embedding, SQLite Dual-FTS5 indexing, `sqlite-vec` indexing, or Markdown export (accelerated via SIMD `SearchValues<string>` fast-path).
   - Recursive hook blocks (`<solo_goal_state>`, `<knowledge_session_context>`, `<claude-mem-context>`, all fail-closed if unclosed) and ephemeral agent blocks (`<persisted-output>`, `<system-reminder>`, fail-closed if unclosed) are stripped automatically to prevent self-amplifying context loops and memory pollution.
3. **12-Class Secret Defense + BiDi & Prompt-Injection Guard (`ContentSecurityGuard`)**
   - Shared across both C# (`ContentSecurityGuard.cs`) and Python (`goal_guard.py`): detects AWS, GitHub Classic/Fine-Grained PAT, Anthropic, OpenAI, Google, Slack, PEM private keys, Stripe live/restricted keys, HuggingFace tokens, npm tokens, and database URIs with embedded passwords across `fact`, `title`, `body_md`, and `tags` — **never echoing matched secret values** in errors, logs, or hook outputs.
   - Rejects invisible/BiDi spoofing code points (including `\u200E`/`\u200F`/`\u2060` and BiDi overrides) and strict prompt-injection payloads on `remember`; applies read-time `[BLOCKED: ... — inspect or delete via forget('<id>')]` neutralization on any pre-existing, externally modified, or `SimilarExisting` vector-neighbor DB row.
4. **Untrusted Repository `verifyCommand` Firewall & Process-Tree Cleanup (`goal_guard.py`)**
   - Both `goal_guard.py init --verify` and the `Stop` hook refuse to execute `verifyCommand` strings containing destructive operations, command substitution (`$(...)`, backticks), network download/exfiltration (`curl`, `wget`, `iwr`, `nc`, `ssh`), encoded PowerShell, or shell piping (`| sh`, `eval`).
   - Timed-out verification commands run in isolated process groups (`CREATE_NEW_PROCESS_GROUP` / `start_new_session`) and terminate the entire child process tree cleanly (`taskkill /F /T` / `killpg`).
   - Zero-LLM `SessionStart` memory recovery and `PreToolUse(Read)` file-context hints open `knowledge.sqlite` strictly read-only (`?mode=ro`, `150 ms` timeout), apply read-time prompt-injection/BiDi neutralization, never block reads, and fail open on error.
   - **Opt-In On-Device LLM Auto-Summarizer (`localSummarizer`, default `off`)**: Runs exclusively via local `ollama run --think=false` CLI subprocess (**zero network imports** in `goal_guard.py`, embedding-only models excluded), enforces fail-closed loopback-only `OLLAMA_HOST` validation (blocks any remote host), redacts `<private>`/context tags/12 secret classes from transcript excerpts *before* prompting, strips `<think>` blocks before JSON parsing, and persists extracted memories strictly through `KnowledgeMcp remember --batch-json --stdin` (UTF-8 safe, full `ContentSecurityGuard` validation — never raw SQL).
5. **Local Storage, Multimodal Ingestion & Export Hardening (`v2.7.0`)**
   - On Linux and macOS, `knowledge.sqlite` (plus `-wal`/`-shm` sidecars) is restricted to owner-only (`0600`) permissions.
   - `import` / `import-notes` runs strictly as a user-invoked CLI command (never exposed as an MCP arbitrary-file-read parameter to prevent LFI via prompt-injected agents).
   - Pure-BCL OOXML (`.xlsx`, `.docx`, `.pptx`) and `.svg` extractors enforce `DtdProcessing.Prohibit` + `XmlResolver = null` (zero XXE), byte-counted decompression caps (20 MB/entry, 50 MB total, 1,000 entries — defeating forged-header ZIP bombs), and archive relationship path-traversal rejection.
   - `PdfExtractor` uses `PdfPig` (with `CVE-2026-135173` fix), never invokes `TryGetForm`, enforces 50 MB / 200 pages / 480 KB bounds, and skips encrypted/malformed PDFs cleanly.
   - Opt-in `--vision` image OCR runs strictly via loopback-only `ollama run --think=false` (`ProcessStartInfo.ArgumentList`, zero network APIs, fail-closed on non-loopback `OLLAMA_HOST`). Zero-LLM `--ocr` (and scanned-PDF / missing-Ollama fallback) runs offline OS-native OCR (`Windows.Media.Ocr` via fixed `-EncodedCommand` reading path strictly from `KMCP_OCR_IMAGE` env var; macOS Apple Vision via `osascript` `ArgumentList`; Linux `tesseract` via `ArgumentList` — zero shell interpolation or network I/O). All Vision and OCR outputs pass `<private>` stripping, 12-class secret redaction, BiDi stripping, and prompt-injection line neutralization before writing to SQLite.
   - `export-notes` enforces strict path-containment (`ResolveSafeChildPath`) and strips `<private>` blocks / legacy secrets before writing Markdown files.
   - `setup` validates HTTPS external URIs before and after redirects and verifies SHA-256 digests before moving downloaded model files into place.
6. **Defense-in-Depth Limitations**
   - Static regex scanning reduces accidental leaks and common prompt-injection vectors, but is not a substitute for OS-level sandboxing or secret managers. Never run coding agents with production root credentials in the environment.

---

## Reporting a Vulnerability

Please **do not** open public GitHub issues for suspected security vulnerabilities.

Instead, report vulnerabilities privately via [GitHub Private Security Advisories](https://github.com/tjdskaqks/knowledge-mcp/security/advisories/new). Include reproduction steps, affected version (`KnowledgeMcp doctor`), and impact assessment.
