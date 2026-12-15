---
name: goal-harness
description: >-
  Structured orchestrator runbook for unattended `/goal` execution. Use whenever
  `/goal` is active or the user requests an overnight/long-running autonomous
  build to initialize `.agents/goal-ledger.json`, isolate each slice in a fresh
  subagent (preventing Context Rot), and persist `knowledge` MCP checkpoints.
---

# Goal Harness Orchestrator

Run `/goal` as a lean orchestrator: keep the main context window clean, delegate each vertical slice to a fresh subagent, and let deterministic hooks verify every gate.

Pairs with two companion skills in this plugin:
- `tdd-slice` — Minimal-change ladder + Red -> Green -> Refactor + proof-driven handoff inside each slice worker.
- `compound-memory` — `knowledge` MCP recall-first discipline, evidence-only memory, and `related_files` freshness tracking.

## 1. Initialize (Once per Goal)

1. Query `knowledge` MCP (`get_project_context(project)` and `get_architecture_note(topic, detail="compact")`) to restore active checkpoints, project decisions, and past gotchas.
2. Break the objective into 2–7 verifiable vertical slices (`S1..Sn`).
3. Create `.agents/goal-ledger.json` with a fast deterministic `verifyCommand` (`dotnet test`, `.\gradlew.bat test`, or `python -m unittest`). Pass `--session-id` when available so the `Stop` verifier binds to the orchestrator session and never traps isolated subagent workers:
   ```bash
   python "<plugin_root>/scripts/goal_guard.py" init \
     --workspace "<repo_root>" \
     --goal "<one-line objective>" \
     --verify "<deterministic test command>" \
     --session-id "<current_session_id>" \
     --slices "S1 title" "S2 title"
   ```
4. Persist the initial checkpoint in `knowledge` MCP:
   `remember(fact="Goal started: <objective> (0/N slices). Verify: <cmd>", category="checkpoint", project="<project>", slot="active-goal")`.

## 2. Isolate Each Slice (Prevent Context Rot)

Execute **one vertical slice per fresh subagent** so build logs, stack traces, and file exploration stay out of the main context window:

1. Dispatch a subagent (`invoke_subagent` in Antigravity or subagent task in Claude Code) with concise **context pointers** (file paths, ADR IDs, slice acceptance criteria, exact test command) and instruct it to follow `tdd-slice` + `compound-memory`.
2. Have the subagent select public seams autonomously, execute Red -> Green -> verification, record any non-obvious dead-end via `remember(category="gotcha", related_files="path/to/file.cs")`, and return a compact summary (commit SHA + test count + changed files + residual risk).
3. Stop calling tools while the subagent runs — Antigravity `/goal` natively waits at **0 token cost** until helpers report back.

## 3. Checkpoint & Compaction Recovery

When a subagent reports verified green tests:

1. Mark the slice passed in the ledger with executed verification proof (`--evidence`):
   ```bash
   python "<plugin_root>/scripts/goal_guard.py" pass-slice \
     --workspace "<repo_root>" --id S<N> --commit "<sha>" \
     --evidence "<exact test command & pass count>" --notes "<summary>"
   ```
2. Overwrite the single active checkpoint slot in `knowledge` MCP (1 call, zero duplicate rows):
   `remember(fact="Slice <N>/<total> passed [<sha>]. Next: S<N+1>.", category="checkpoint", project="<project>", slot="active-goal")`.
3. On context compaction or session resume, `SessionStart` (Antigravity/Claude/Codex/Gemini) and `PreCompress` -> `BeforeAgent` (Gemini CLI) inject a deterministic, clock-free `<= 2,048 B` inline `<solo_goal_state>` block containing goal progress, pending slices, last passed proof, `dirtySinceLastVerify` status, and any unresolved `openErrors` (silent when no goal is active).

## 4. Deterministic Completion, Incomplete Distinction & Cancellation

- **Completion**: Once all slices pass and `verifyCommand` is green, stop normally. The `Stop` hook verifies `.agents/goal-ledger.json`, checks for Git merge conflicts, executes `verifyCommand`, and marks the ledger `completed`. Emit `<!-- GOAL_COMPLETE -->` only after all checks are green, and clear or update the active checkpoint with `forget("mem:<project>:checkpoint:active-goal")` or final handoff notes.
- **Incomplete (Not Silent Success)**: If `maxStopContinuations` is exhausted before all slices and `verifyCommand` pass, `goal_guard.py` explicitly marks the ledger `status: "incomplete"` with `unverifiedReason` so an unfinished goal is never mistaken for a clean completion.
- **Cancellation**: When the user asks to stop or cancel `/goal`, run `goal_guard.py cancel --workspace "<repo_root>"` before emitting `<!-- GOAL_CANCELLED -->`.
- **Policy Overrides (Optional)**: Default preset is `balanced` (active `/goal`: `deny` destructive commands, secret leaks, test skips, and shell test-bypass flags like `--no-verify`/`--skip-tests`/`-DskipTests`/`gradle -x test`; interactive chat: prompt on destructive commands & secrets so intentional work passes in 1 click). Adjust globally with `goal_guard.py config --preset <balanced|strict|permissive>` / `--set key=value`, or per-goal via `init` flags.
