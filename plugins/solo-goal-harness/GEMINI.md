# Solo Goal Harness (Gemini CLI Extension)

Pair this extension with the `knowledge` MCP server (`KnowledgeMcp`) for persistent cross-agent memory and safe autonomous multi-slice execution.

## Core Operating Rules
1. **Recall Before Designing**: Start every task or resume by calling `get_project_context(project)` and `get_architecture_note(topic)` on the `knowledge` MCP server.
2. **TDD Vertical Slices**: Break work into 2–7 vertical slices (`S1..Sn`). For each slice, write or update a failing test first (Red), implement the minimal fix (Green), refactor, and run the deterministic test command before moving on.
3. **Checkpoint & Compound Memory**:
   - Track active multi-slice runs in `.agents/goal-ledger.json` via `python "<extension_dir>/scripts/goal_guard.py" init ...` and `pass-slice ...`.
   - Overwrite a single active checkpoint slot with `remember(fact="...", category="checkpoint", project="<project>", slot="active-goal")`.
   - Record non-obvious gotchas or architectural decisions with `remember(..., category="gotcha"|"decision", related_files="path/to/file.cs")` (comma-separated paths) so freshness is tracked automatically.
4. **Safety Guardrails**: Never bypass failing tests (`--no-verify`, `--skip-tests`, `.skip`) or run destructive git/shell resets (`git reset --hard`, `rm -rf /`, `git push --force`) without explicit user approval.
