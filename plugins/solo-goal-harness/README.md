# Solo Goal Harness (`v2.0.0`)

**English** | [한국어](README.ko.md)

A universal autonomous goal harness plugin for **Antigravity**, **Claude Code**, **Gemini CLI**, and **OpenAI Codex CLI**, designed to pair with [KnowledgeMcp](../../README.md).

## What It Solves

| Autonomous Failure Mode | How `solo-goal-harness` Fixes It |
|---|---|
| **False completion** ("All done!" with broken tests) | Deterministic `Stop` hook verifies `.agents/goal-ledger.json`, checks Git conflict markers, and runs `verifyCommand` before allowing stop. |
| **Subagent trap** (`Stop` hook blocking helper subagents) | Binds `ownerSessionId` in `.agents/goal-ledger.json` so subagents finishing 1 slice are never blocked by remaining slices. |
| **Compaction amnesia** (losing progress after context compact) | `SessionStart` hook injects a compact pointer to `.agents/goal-ledger.json` whenever a goal is active (silent otherwise). |
| **Runaway retry loops** (burning tokens on identical failures) | `PostToolUse` + `PreInvocation` circuit breaker halts after repeated identical failing commands (default: 3). |
| **Test cheating** (`--no-verify`, `.skip`, `Skip =`) | Anti-skip gate blocks test-bypass flags and test-skip edits during active goals. |
| **Destructive blast radius** (`git reset --hard`, `rm -rf /`, `git push --force`) | `PreToolUse` firewall: `balanced` default prompts in interactive chat (1 click) and denies during unattended `/goal`. |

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
- **Codex CLI**: Load the `skills/` directory via `.codex-plugin/plugin.json` or copy `skills/*` into `~/.codex/skills/`.

## Configurable Policy Presets

The default preset is **`balanced`** (smart defaults with zero friction during interactive work):

| Policy Key | `balanced` (Default) | `strict` | `permissive` |
|---|---|---|---|
| `destructiveInteractive` | `force_ask` / `ask` | `deny` | `force_ask` / `ask` |
| `destructiveGoal` | `deny` | `deny` | `force_ask` / `ask` |
| `outsideWriteInteractive` | `allow` | `force_ask` / `ask` | `allow` |
| `outsideWriteGoal` | `force_ask` / `ask` | `deny` | `allow` |
| `antiTestSkip` | `true` | `true` | `false` |
| `runVerifyOnStop` | `true` | `true` | `false` |
| `maxIdenticalFailures` | `3` | `3` | `5` |

```bash
# Inspect current effective policy
python scripts/goal_guard.py config --show

# Switch global preset
python scripts/goal_guard.py config --preset strict

# Override a single option
python scripts/goal_guard.py config --set outsideWriteGoal=deny
```
