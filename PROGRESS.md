# Progress — agent-gates

## BLOCKED — plan 01 M1 needs a human decision (2026-12-18)
**What:** M1 (Core library) is complete on branch `feature/m1-core-library`, all tests green locally (Core.Tests 59/59 on net8.0 and net10.0), but it cannot be merged under the review rules.
**Why:** the security reviewer raised a new blocking finding in its third and final round (00 §5.4 allows 3 rounds; the human's standing instructions allow at most two re-reviews): `Paths.realPath` split link targets on '\\' on every platform, so on Linux a link named `a\\..` could be resolved as `a`, `..` and escape the root. Merge criteria (00 §6.2) require blocking findings to be *confirmed* resolved by the reviewer.
**What was done:** the finding is fixed in commit 3b8b565 (separators are '/' everywhere and '\\' only on Windows) with a test for both platforms ("a backslash is a name character on Linux and macOS, a separator on Windows"); CI runs it on Linux and Windows. The reviewer's other round-3 notes are non-blocking: `canonicalRoot` input documented as trusted; `Git.exec` staying public accepted with conditions (hardening inside `exec`, allow-list follow-up in plan 05 M4).
**Review history:** round 1 — 2 blocking (reviewer) + 2 blocking (security); round 2 — reviewer approved, security 1 blocking ('..' in link targets collapsed lexically); round 3 — security 1 blocking (this one). Each was a real bypass of the symlink-containment check and each was fixed with a test.
**Decision needed:** either (a) approve merging M1 with the round-3 fix unconfirmed by the reviewer, or (b) authorize one more security-review round on commit 3b8b565, after which M1 merges if it approves.
**Meanwhile:** plan 05 depends on plan 01 and waits. Work continues on plan 02 in its own repository (`fsharp-cognitive-complexity`), which does not depend on this branch until its integration milestone (M6); see that repo's DECISIONS.md.

## Current
Milestone: plan 01 M1 — Core library (branch feature/m1-core-library)
Status: blocked (see BLOCKED above)

## Milestones (plan 01 — change guard)
- [x] M0 — Scaffolding (merged 2026-12-17)
  - [x] T0.4 Bootstrap main, private GitHub repo
  - [x] T0.1 Repo layout, projects, build settings, tool manifest
  - [x] T0.2 CI workflow
  - [x] T0.3 `--help`/`--version`; tool packs and installs from a local feed (integration test)
- [ ] M1 — Core library
  - [x] T1.1 Process.run
  - [x] T1.2 Hardened Git runner and functions
  - [x] T1.3 Diff.parse
  - [x] T1.4 Findings, fingerprint, Sarif.write/read
  - [x] T1.5 Paths and Text.sanitizeForTerminal
  - [x] T1.6 FixtureRepo (tests/AgentGates.TestSupport)
- [ ] M2 — Rule engine and C# rules
- [ ] M3 — F# rules
- [ ] M4 — Test integrity
- [ ] M5 — MSBuild, editorconfig, dependencies, change shape
- [ ] M6 — Config, SARIF, polish, release prep

## Follow-ups (non-blocking review findings, ideas)
- M0 security: commit `packages.lock.json` files and restore in locked mode in CI. Deferred: nuget.org versions are immutable and all versions are pinned; revisit before the first release tag.
- M0 security: integration-test child processes inherit the full environment. Deferred: CI uses no secrets; once `Process.run` (M1) has a minimal-environment option, switch the test helper to it.
- M0 security: `Cli.main` prints `ex.Message` unsanitized. `Text.sanitizeForTerminal` exists since M1; apply it at the CLI boundary in M2 when the CLI starts reading repositories.
- M0 security: CI runs on every branch push. Keep secrets and write scopes out of `ci.yml`; any release workflow must be separate and run only on trusted refs.
- M0 security: temp-dir cleanup failures in the integration test are swallowed (leak only, random names). Accepted.

- M1 security: orphaned grandchildren when a child exits normally but leaves pipes open (needs job objects / process groups). See ADR-006.
- M1 security: restrict `Git.exec` to an allow-list once the gate runner's needs are known (plan 05 M4). See ADR-006.
- M1 security: callers of `Sarif.read` must map locations through `Paths` and reject failures (plan 05 M1).

## Notes for the next session
- `Globs.fs` and `Config.fs` from plan 01 §7 are not in M1's tasks; add them in M2/M6 when first needed.
- The Core test suite takes about 2 minutes on Windows (the 200-case diff property test commits per case).
- The tool-install integration test packs with `--no-build`: build the whole solution in the same configuration first.
- Expecto is 10.2.3 (ADR-003); FCS must be 43.13.405 to match FSharp.Core 10.1.405 (ADR-002).
