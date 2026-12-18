# Progress — agent-gates

## Current
Milestone: plan 01 M1 — Core library (next)
Status: not started

## Milestones (plan 01 — change guard)
- [x] M0 — Scaffolding (merged 2026-12-17)
  - [x] T0.4 Bootstrap main, private GitHub repo
  - [x] T0.1 Repo layout, projects, build settings, tool manifest
  - [x] T0.2 CI workflow
  - [x] T0.3 `--help`/`--version`; tool packs and installs from a local feed (integration test)
- [ ] M1 — Core library
- [ ] M2 — Rule engine and C# rules
- [ ] M3 — F# rules
- [ ] M4 — Test integrity
- [ ] M5 — MSBuild, editorconfig, dependencies, change shape
- [ ] M6 — Config, SARIF, polish, release prep

## Follow-ups (non-blocking review findings, ideas)
- M0 security: commit `packages.lock.json` files and restore in locked mode in CI. Deferred: nuget.org versions are immutable and all versions are pinned; revisit before the first release tag.
- M0 security: integration-test child processes inherit the full environment. Deferred: CI uses no secrets; once `Process.run` (M1) has a minimal-environment option, switch the test helper to it.
- M0 security: `Cli.main` prints `ex.Message` unsanitized. Apply `Text.sanitizeForTerminal` (M1) at the CLI boundary once it exists.
- M0 security: CI runs on every branch push. Keep secrets and write scopes out of `ci.yml`; any release workflow must be separate and run only on trusted refs.
- M0 security: temp-dir cleanup failures in the integration test are swallowed (leak only, random names). Accepted.

## Notes for the next session
- The tool-install integration test packs with `--no-build`: build the whole solution in the same configuration first.
- Expecto is 10.2.3 (ADR-003); FCS must be 43.13.405 to match FSharp.Core 10.1.405 (ADR-002).
