---
name: tdd-slice
description: >-
  Vertical-slice Test-Driven Development workflow (Red -> Green -> Refactor)
  with strict anti-test-skip discipline and single-commit handoff. Use when
  implementing a feature or bug fix slice inside `/goal` or interactive work.
---

# TDD Vertical Slice

Ship one complete, verifiable vertical slice at a time without inflating scope or skipping tests.

## 1. Choose the Public Seam
- Pick the narrowest public boundary that proves real behavior (API endpoint, service entrypoint, CLI command, or repository contract).
- Avoid mocking internal helpers when an in-memory or temporary SQLite/filesystem harness is fast (< 3s).

## 2. Red -> Green -> Refactor
1. **Red**: Write or update a failing test that encodes the acceptance criteria and edge cases. Run the test suite to confirm it fails for the expected reason.
2. **Green**: Write the minimal production code required to make the test pass. Do not add speculative abstractions, extra interfaces, or unrelated refactors.
3. **Refactor**: Clean up duplication and naming while keeping the test suite green.

## 3. Anti-Skip & Verification Gate
- **Never** bypass verification with `--no-verify`, `--skip-tests`, `.skip`, `Skip = "..."`, or `@Disabled` during active slices.
- Run the full deterministic verification command (e.g., `dotnet build` + `dotnet test`, `./gradlew test`, `python -m unittest`, or `npm test`) and IDE diagnostics when available.
- If a fix fails twice for the same root cause, stop retrying the same command—inspect logs/assumptions and record the dead-end before switching approach.

## 4. Handoff
- Keep changes scoped to the slice and commit cleanly when requested.
- Return a compact summary: commit SHA (if committed), exact test command + pass count, changed file paths, and any non-obvious `gotcha` stored via `knowledge` MCP.
