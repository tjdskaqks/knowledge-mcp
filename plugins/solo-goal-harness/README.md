# Solo Goal Harness (`v2.4.0`)

**English** | [한국어](README.ko.md)

A universal autonomous goal harness plugin for **Antigravity**, **Claude Code**, **Gemini CLI**, and **OpenAI Codex CLI**, designed to pair with [KnowledgeMcp](../../README.md).

## What It Solves

| Autonomous Failure Mode | How `solo-goal-harness` Fixes It |
|---|---|
| **False completion** ("All done!" with broken tests) | Deterministic `Stop` hook verifies `.agents/goal-ledger.json`, checks Git conflict markers, runs `verifyCommand`, and marks `status: "incomplete"` (with `unverifiedReason`) if continuations exhaust. |
| **Subagent trap** (`Stop` hook blocking helper subagents) | Binds `ownerSessionId` in `.agents/goal-ledger.json` so subagents finishing 1 slice are never blocked by remaining slices. |
| **Compaction amnesia** (losing progress after context compact) | `SessionStart` + Gemini `PreCompress`->`BeforeAgent` inject a deterministic, clock-free, priority-weighted `<= 2,048 B` inline `<solo_goal_state>` block (`open_errors` > `pending_slices` + `dirtySinceLastVerify` > `last_passed` `--evidence` > `recent_edits`; silent when idle). |
| **Runaway retry loops** (burning tokens on identical failures) | `PostToolUse` + `PreInvocation` circuit breaker halts after repeated identical failing commands (default: 3), structurally resolves `openErrors` on command success, and redacts `<private>` + secrets before writing state. |
| **Test cheating** (`--no-verify`, `git commit -n`, `--skip-tests`, `-DskipTests`, `gradle -x test`, `.skip`) | Anti-skip gate blocks both shell test-bypass flags and test-skip file edits during active goals. |
| **Destructive blast radius & poisoned repo ledgers** (`git reset --hard`, malicious `verifyCommand`) | `PreToolUse` / `BeforeTool` firewall + `verifyCommand` injection firewall in both `init` and `Stop` (blocks network exfil, command substitution, encoded PowerShell, `| sh`, `eval`). |
| **Hardcoded secret leaks** (12 classes: AWS, GitHub, Anthropic, OpenAI, Google, Slack, PEM, Stripe, HuggingFace, npm, DB URIs) | Static secret scan gate inspects file writes and shell commands (`balanced`: `force_ask`/`ask` interactively, `deny` in active `/goal`) without ever echoing the matched secret value. |
| **Missing file-level gotcha context & Windows hook hangs** | Zero-LLM read-only `PreToolUse(Read)` file-context hints (`fileContextHint`, `<= 300 B`, once/session, fail-open), TTY `stdin` hang guard, `resume` re-injection skip, 256 KB `hook-errors.log` rotation, and full process-tree cleanup on `verifyCommand` timeout. |

## Included Skills

- [`goal-harness`](skills/goal-harness/SKILL.md) — Orchestrator runbook for vertical-slice `/goal` execution & checkpointing.
- [`tdd-slice`](skills/tdd-slice/SKILL.md) — Red -> Green -> Refactor vertical-slice discipline with zero test-skipping.
- [`compound-memory`](skills/compound-memory/SKILL.md) — Recall-first `knowledge` MCP workflow with `related_files` staleness checks.

## Multi-Agent Installation

- **Antigravity**: Copy this directory to `~/.gemini/config/plugins/solo-goal-harness` (or run `KnowledgeMcp setup`).
- **Claude Code**:
  ```bash
  claude plugin marketplace add tjdskaqks/knowledge-mcp
  claude plugin install solo-goal-harness@knowledge-mcp-marketplace
  ```
- **Gemini CLI**:
  ```bash
  gemini extensions install https://github.com/tjdskaqks/knowledge-mcp --path plugins/solo-goal-harness
  ```
  Native hook definitions (`SessionStart`, `PreCompress`, `BeforeAgent`, `BeforeTool`, `AfterTool`, `AfterAgent`, ms timeouts) are shipped in [`hooks/gemini-hooks.json`](hooks/gemini-hooks.json) (kept separate from Claude Code's `hooks/hooks.json` so seconds vs. milliseconds timeouts and event names never collide). Merge into `.gemini/settings.json` or replace `hooks/hooks.json` in a standalone Gemini extension install.
- **Codex CLI**: Load via `.codex-plugin/plugin.json` (which auto-wires `skills/*` and native [`hooks/codex-hooks.json`](hooks/codex-hooks.json) using `${PLUGIN_ROOT}`), or copy `skills/*` into `~/.codex/skills/`.

## Configurable Policy Presets

The default preset is **`balanced`** (smart defaults with zero friction during interactive work):

| Policy Key | `balanced` (Default) | `strict` | `permissive` |
|---|---|---|---|
| `destructiveInteractive` | `force_ask` / `ask` | `deny` | `force_ask` / `ask` |
| `destructiveInGoal` | `deny` | `deny` | `force_ask` / `ask` |
| `outsideWriteInteractive` | `allow` | `force_ask` / `ask` | `allow` |
| `outsideWriteInGoal` | `force_ask` / `ask` | `deny` | `allow` |
| `antiTestSkip` | `deny` | `deny` | `off` |
| `secretScanInteractive` | `force_ask` / `ask` | `deny` | `off` |
| `secretScanInGoal` | `deny` | `deny` | `force_ask` / `ask` |
| `fileContextHint` | `true` | `true` | `false` |
| `stopVerify` | `true` | `true` | `true` |
| `maxIdenticalFailures` | `3` | `2` | `5` |

```bash
# Inspect current effective policy
python scripts/goal_guard.py config --show

# Switch global preset
python scripts/goal_guard.py config --preset strict

# Override a single option
python scripts/goal_guard.py config --set outsideWriteInGoal=deny
```
