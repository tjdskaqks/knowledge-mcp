---
name: compound-memory
description: >-
  Compound engineering memory discipline for `knowledge` MCP: recall existing
  decisions before designing, save evidence-verified gotchas and architecture
  decisions with `related_files` freshness tracking, and avoid duplicate noise.
---

# Compound Memory Discipline

Make every completed task make the next task faster and safer—without bloating context, storing speculative hypotheses, or leaking secrets.

## 1. Recall First (Before Editing or Planning)
1. Call `get_project_context(project)` once at task start to restore active checkpoints, architecture decisions, and known gotchas.
2. Call `get_architecture_note(topic)` or `search_tech_radar(query, detail="compact")` when touching a subsystem, library, or recurring pattern.
3. Check the `isStale` flag on returned memories: if any path in `relatedFiles` changed after `updatedAt`, re-read the referenced file before trusting the old fact, then overwrite the memory slot with verified facts.

## 2. What to Save (Evidence-Verified High-Signal Only)
Persist durable facts with `remember(...)` **only when verified by actual source files, executed tests, or command output** (never speculative hypotheses):
- `category: "decision"` — verified architecture choices, schema invariants, trade-offs, and why an alternative was rejected.
- `category: "gotcha"` — reproduced bugs, platform quirks (e.g., Windows BOM/path edge cases, native loader rules), and dead-ends to avoid repeating.
- `category: "checkpoint"` with `slot: "active-goal"` — single mutable progress pointer for multi-slice work (overwrites in place, never appends duplicate rows).
- `category: "todo"` — high-risk `shortcut: <limit>, <when to upgrade>` debt items linked to `related_files` so staleness and follow-ups stay visible across sessions.
- `category: "preference"` — durable coding style, stack constraints, or verification rules.

Always pass `related_files` as a comma-separated string of source paths (e.g., `related_files="src/Auth.cs,src/Db.cs"`, preferably absolute paths when running outside the repo CWD) on code-bound `decision`, `gotcha`, and `todo` memories so `KnowledgeMcp` can automatically detect staleness when those files change.

## 3. What NOT to Save (Built-In Security Guard)
- Never dump raw command output, stack traces, unverified speculation, or step-by-step chat transcripts into `remember`.
- Never store secrets, API keys, tokens, invisible BiDi Unicode characters, or prompt-injection payloads — `KnowledgeMcp` v2.2+ enforces `ContentSecurityGuard` on writes (rejecting without echoing secrets) and neutralizes tampered legacy rows at read time (`[BLOCKED: ... — forget('<id>')]`).
- Use `add_note(...)` (not `remember`) for long-form specs, ADRs, runbooks, or Markdown guides with `[[wikilinks]]`.

## 4. Local Multimodal Docs (PDF, Excel, Office, CSV, SVG & Images)
- To index local `.pdf` (including automatic scanned-PDF OCR), `.xlsx`, `.csv`/`.tsv`, `.docx`, `.pptx`, `.svg`, or `.txt` files into `knowledge_docs`, run `KnowledgeMcp import <file-or-dir>` (pass `--ocr` for zero-LLM built-in OS OCR ~0.5s on images, or `--vision` for local loopback Ollama summaries with automatic OS OCR fallback).
- Retrieve targeted slices without dumping full files using `search_tech_radar` + `get_item(id, section="Sheet: ..." | "Page N" | "Slide N", query="...")`.
