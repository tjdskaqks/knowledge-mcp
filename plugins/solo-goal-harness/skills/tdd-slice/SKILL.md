---
name: tdd-slice
description: >-
  Vertical-slice Test-Driven Development workflow (Red -> Green -> Refactor)
  with minimal-change discipline, Never-Cut safety invariants, proof-driven
  verification, and single-commit handoff. Use when implementing a feature or
  bug fix slice inside `/goal` or interactive work.
---

# TDD Vertical Slice

Ship one complete, verifiable vertical slice at a time without inflating scope, skipping tests, or claiming unverified fixes.

## 1. Before Writing Code (Minimal-Change Ladder)
Be thorough when reading, minimal when writing:
1. **Read scope first**: Inspect every caller, test, fixture, config, and export your change reaches before editing.
2. **Eliminate unrequested work**: Skip unrequested options, abstractions, wrappers, or "for later" scaffolding.
3. **Reuse existing code**: Prefer helpers, services, components, and conventions already in this repository.
4. **Use stdlib / platform features**: Prefer standard library or platform primitives unless the codebase already has a house wrapper/component.
5. **Respect installed dependencies**: Never add a new package for a few lines of logic. Write the minimum clear code (never unreadable code-golf).

**Never-Cut Safety Invariants**: Never trim trust-boundary input validation, data-loss error handling, security checks, accessibility, or explicit user requirements to shrink a diff.

## 2. Choose the Public Seam & Bug-Fix Rule
- Pick the narrowest public boundary that proves real behavior (API endpoint, service entrypoint, CLI command, or repository contract).
- Avoid mocking internal helpers when an in-memory or temporary SQLite/filesystem harness is fast (< 3s).
- **Bug fixes**: Grep every caller of the function you touch before editing, and fix the root cause once in shared code.

## 3. Red -> Green -> Refactor & Proof-Driven Verification
1. **Red (Reproducer)**: Write or update a failing test encoding the acceptance criteria or bug reproducer. For bugs or security boundaries (input, SQL, path, auth), static inspection alone is a `[HYPOTHESIS]` — prove it with an executed test.
2. **Green**: Implement the minimal production code required to make the test pass.
3. **Refactor**: Clean up duplication and naming while keeping the test suite green.
4. **Anti-Skip Gate**: **Never** bypass verification with `--no-verify`, `git commit -n`, `--skip-tests`, `-DskipTests`, `gradle -x test`, `.skip`, `Skip = "..."`, or `@Disabled`.
5. Run the full deterministic verification command (`dotnet build` + `dotnet test`, `./gradlew test`, `python -m unittest`, or `npm test`) after the final edit; if a fix fails twice for the same root cause, stop retrying and diagnose assumptions before switching approach.

## 4. Honest Handoff
- Keep changes scoped to the slice and pass `--evidence "<test summary>"` when marking slices in `goal_guard.py pass-slice`.
- Mark any intentional temporary compromise inline as `shortcut: <limit>, <when to upgrade>` and track high-risk shortcuts via `knowledge` MCP `remember(category="todo", related_files="...")`.
- Return a compact summary: commit SHA (if committed), exact test command + pass count (`[PROVEN]`), changed files, and **1–2 lines of `Unchecked / Residual Risk`** stating what was skipped or not verified.
