# Solo Goal Harness (Gemini CLI Extension)

Pair this extension with the `knowledge` MCP server (`KnowledgeMcp`) for persistent cross-agent memory and safe autonomous multi-slice execution.

## Core Operating Rules
1. **Recall Before Designing**: Start every task or resume by calling `get_project_context(project)` and `get_architecture_note(topic, detail="compact")` on the `knowledge` MCP server.
2. **Minimal-Change TDD Vertical Slices**: Read affected callers first, reuse existing codebase helpers/stdlib/dependencies before writing new code, and **never** cut trust-boundary validation, data-loss error handling, security, or accessibility. Break work into 2–7 vertical slices (`S1..Sn`), write a failing test first (Red), implement the minimal fix (Green), refactor, and run the deterministic test command before moving on.
3. **Checkpoint & Evidence-Only Memory**:
   - Track active multi-slice runs in `.agents/goal-ledger.json` via `python "<extension_dir>/scripts/goal_guard.py" init ...` and `pass-slice --evidence "..." ...`.
   - Overwrite a single active checkpoint slot with `remember(fact="...", category="checkpoint", project="<project>", slot="active-goal")`.
   - Record only verified gotchas, architectural decisions, or high-risk `shortcut:` debt with `remember(..., category="gotcha"|"decision"|"todo", related_files="path/to/file.cs")` so freshness is tracked automatically.
4. **Proof-First Reporting & Safety Guardrails**: Never bypass failing tests (`--no-verify`, `git commit -n`, `--skip-tests`, `-DskipTests`, `gradle -x test`, `.skip`) or run destructive git/shell resets without explicit user approval. Report fixes as `[PROVEN]` only after executed verification (otherwise label `[HYPOTHESIS]`), and note any unchecked items or residual risk in 1–2 closing lines.
