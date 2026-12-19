# Progress — agent-gates

## BLOCKED
What: M3 is finished on `feature/m3-fsharp-rules` but not merged.
Why: the third and last security round (00 §5.4) ended with one blocking finding. It is fixed, but no reviewer has confirmed the fix.
- Finding: `renameImplicitSymbols` added a suffix as long as the longest run of underscores in the file, so a 2 MB file could grow to about 10^11 characters before any time limit applied.
- Fix: a short suffix that does not occur in the text (`_cg0` …, or a hash of the text). Two tests ran out of memory before the fix and pass after it. The other findings of rounds 1 and 2 are confirmed as resolved; the reviewer approved in round 2.
Decision needed: allow one more security round limited to this fix (recommended; M1 was finished the same way), or merge without it.

## Current
Milestone: plan 01 M3 — F# rules (branch feature/m3-fsharp-rules)
Status: blocked (see above)

## Milestones (plan 01 — change guard)
- [x] M0 — Scaffolding (merged 2026-12-17)
  - [x] T0.4 Bootstrap main, private GitHub repo
  - [x] T0.1 Repo layout, projects, build settings, tool manifest
  - [x] T0.2 CI workflow
  - [x] T0.3 `--help`/`--version`; tool packs and installs from a local feed (integration test)
- [x] M1 — Core library (merged 2026-12-18; one more security round, per the owner's standing instruction to take the recommended option: round 4 approved, its Windows drive-relative link finding fixed and approved in round 5)
  - [x] T1.1 Process.run
  - [x] T1.2 Hardened Git runner and functions
  - [x] T1.3 Diff.parse
  - [x] T1.4 Findings, fingerprint, Sarif.write/read
  - [x] T1.5 Paths and Text.sanitizeForTerminal
  - [x] T1.6 FixtureRepo (tests/AgentGates.TestSupport)
- [x] M2 — Rule engine and C# rules (merged 2026-12-19; reviewer approved in round 1, security in round 3)
  - [x] T2.1 Model, Collect, Rules.evaluate
  - [x] T2.2 CSharpScan for CG001, CG002, CG010–CG015
  - [x] T2.3 Text renderer, `--format json`
  - [x] T2.4 docs/rules (plus CG000, ADR-008)
- [ ] M3 — F# rules
  - [x] T3.1 Spike: FCS parsing without a project (ADR-010)
  - [x] T3.2 FSharpScan for CG001, CG002, CG020–CG025
  - [x] T3.3 Enclosing symbols for F#
- [ ] M4 — Test integrity
- [ ] M5 — MSBuild, editorconfig, dependencies, change shape
- [ ] M6 — Config, SARIF, polish, release prep

## Follow-ups (non-blocking review findings, ideas)
- M0 security: commit `packages.lock.json` files and restore in locked mode in CI. Deferred: nuget.org versions are immutable and all versions are pinned; revisit before the first release tag.
- M0 security: integration-test child processes inherit the full environment. Deferred: CI uses no secrets; once `Process.run` (M1) has a minimal-environment option, switch the test helper to it.
- M0 security: CI runs on every branch push. Keep secrets and write scopes out of `ci.yml`; any release workflow must be separate and run only on trusted refs.
- M0 security: temp-dir cleanup failures in the integration test are swallowed (leak only, random names). Accepted.

- M1 security: orphaned grandchildren when a child exits normally but leaves pipes open (needs job objects / process groups). See ADR-006.
- M1 security: restrict `Git.exec` to an allow-list once the gate runner's needs are known (plan 05 M4). See ADR-006.
- M1 security (round 5): `canonicalRoot` falls back to a lexically normalized root when `realPath` returns None; make it report an error instead.
- M1 security (round 4): `repoPath` maps '\' to '/' on every platform (fail-closed); git-reported paths must go through `ofGitPath`, never `repoPath`.
- M1 security: callers of `Sarif.read` must map locations through `Paths` and reject failures (plan 05 M1).

- M2 security: about 10 parser threads with 256 MB reserved stacks are untested in memory-limited Linux containers.
- M2: CG000 is an error with no exemption until `allow` entries exist (M6); more than 2 000 open `<` in one statement also triggers it.

- M3 security: C# `#if` branches that need a mix of symbols (`A && !B`) are not scanned and not reported (ADR-009). F# now covers every branch (ADR-010); do the same for C# before the first release.

## Notes for the next session
- M4: `isInTestProject` in FSharpScan.fs is a stand-in for the `testProjects` globs (ADR-010); replace it.
- FCS must be called with `Async.StartImmediateAsTask` from `onParserThread`, or it parses on a small stack (ADR-010).
- Run the hostile-input tests with `DOTNET_GCHeapHardLimit=0x100000000` when changing the limits, so that a mistake cannot exhaust the machine's memory.
- `Globs.fs` and `Config.fs` from plan 01 §7 are not in M1's tasks; add them in M2/M6 when first needed.
- The Core test suite takes about 2 minutes on Windows (the 200-case diff property test commits per case).
- The tool-install integration test packs with `--no-build`: build the whole solution in the same configuration first.
- Expecto is 10.2.3 (ADR-003); FCS must be 43.13.405 to match FSharp.Core 10.1.405 (ADR-002).
