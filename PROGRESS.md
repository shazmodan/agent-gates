# Progress — agent-gates

## Current
Milestone: none open. All plans are done
Status: gate 0.4.0 (2026-12-24), change-guard 0.1.2 (2026-12-23) and fsmutate 0.1.1 (2026-12-22) are released (`publish.yml`, ADR-032); `AgentGates.Core` is not. The gate runs on this repository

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
- [x] M3 — F# rules (merged 2026-12-19; reviewer approved in round 2, security in round 4, an extra round the owner approved)
  - [x] T3.1 Spike: FCS parsing without a project (ADR-010)
  - [x] T3.2 FSharpScan for CG001, CG002, CG020–CG025
  - [x] T3.3 Enclosing symbols for F#
- [x] M4 — Test integrity (merged 2026-12-19; reviewer approved in round 1, security in round 2)
  - [x] T4.1 Test discovery for C# and F#
  - [x] T4.2 Rules CG030–CG036, search in unchanged files (ADR-012)
  - [x] T4.3 Assertion patterns and test project globs as typed settings (the file is M6)
- [x] M5 — MSBuild, editorconfig, dependencies, change shape (merged 2026-12-20; reviewer and security approved in round 3, their minor findings fixed after it and covered by tests)
  - [x] T5.1 MsBuildScan: CG003, CG005, CG040–CG042
  - [x] T5.2 EditorConfigScan: CG004
  - [x] T5.3 CG050, CG051, CG060, CG061
  - [x] T5.4 CG090–CG092, `--accept-config-change`
  - Required in M5 by the M4 reviews; the first two block any release:
    - [x] S8: tests moved (or a copy planted) below a project file that is new in the change, or in no solution, count as compiled and nothing is reported.
    - [x] S9: `Compile Remove`, or a removed `Compile Include`, in a project file switches off unchanged test files and nothing is reported.
    - [x] S10/N2: tests removed outside of the test projects give only a CG000 note, so the gate passes; make it a warning.
    - [x] S11: the error for a path that is too deep must name the path.
    - [x] N1: `*Test.csproj` and `*Test.fsproj` ignore case, so `Contest.csproj` and `Latest.csproj` count as test projects and CG023 is not reported there.
    - [x] Measure the search times in ADR-012 again; F# files outside of the test projects are now scanned for tests too.
- [x] M6 — Config, SARIF, polish, release prep (merged 2026-12-20; reviewer approved in round 3, security in round 2)
  - [x] T6.1 `.changeguard.json`, `allow`, severities, JSON schema (ADR-014)
  - [x] T6.2 `--format sarif`, `--output`, `--list-rules`, `--explain`, `--config`
  - [x] T6.3 README and docs/configuration.md
  - [x] T6.4 The gate runs on this repository in CI and in the fast checks
  - [x] T6.5 Speed test
  - [x] T6.6 Tags `core-v0.1.0` and `change-guard-v0.1.0`

## Milestones (plan 05 — gate runner)
- [x] M0 — Skeleton (merged 2026-12-20; reviewer approved in round 1, security in round 2)
  - [x] T0.1 Project, tests, package, `--help`, `--version`
  - [x] T0.2 `gate.json`: strict reading, validation, schema
  - [x] T0.3 Plan 05 in docs/plan.md
- [x] M1 — Step runner, command steps, SARIF ingestion, basic report (merged 2026-12-20; reviewer and security approved in an extra fourth round, per the owner's standing instruction to take the recommended option; merged with CG030 as the one known error)
  - [x] T1.1 Runner: modes, `dependsOn`, timeout, timing
  - [x] T1.2 Command steps and their SARIF
  - [x] T1.3 Text and agent reports, classified by changed lines (ADR-016)
- [x] M2 — Builtins: build, format, change-guard (merged 2026-12-20; both reviewers approved in round 4, an extra round the owner approved)
  - [x] T2.1 Spike: reading binary logs (ADR-017)
  - [x] T2.2 Build step
  - [x] T2.3 Format step (ADR-018)
  - [x] T2.4 Change-guard step (ADR-018)
- [x] M3 — Tests and diff coverage (merged 2026-12-21; both reviewers approved in round 2)
  - [x] Three security follow-ups of M2
  - [x] T3.1 Spike: `dotnet test`, TRX, coverage (ADR-019)
  - [x] T3.2 Test step
  - [x] T3.3 Diff-coverage step
- [x] M4 — Baseline and ratchet (merged 2026-12-21; reviewer approved in round 1, security in round 2)
  - [x] T4.1 Working tree of the base (ADR-020)
  - [x] T4.2 Remembered results
  - [x] T4.3 Classification with a baseline
  - [x] T4.4 `gate.json` and the fast checks of this repository (the owner approved them, merged 2026-12-21)
- [x] M5 — Hints, explain, init, doctor, nuget-audit, markdown
  - [x] T5.1 Hints
  - [x] T5.2 explain, init, doctor
  - [x] T5.3 nuget-audit
  - [x] T5.4 Markdown and the summary of a workflow
- [x] M6 — Integration docs, dogfooding, release prep
  - [x] T6.1 README, docs/gate.md
  - [x] T6.2 docs/agents.md, with the hooks of Claude Code verified (ADR-022)
  - [x] T6.3 The gate on this repository: CI runs it on branches (the owner approved `gate.json` on 2026-12-21)
  - [x] T6.4 Tag `gate-v0.1.0` (2026-12-21)

## Plan 02 — F# complexity analyzers (repository fsharp-cognitive-complexity)
- [x] M6 — Step `fsharp-analyzers` (merged 2026-12-21; reviewer approved in round 1, security in round 2)
  - [x] T6.1 The step (ADR-023)
  - [x] T6.2 Measured values
  - [x] T6.3 Baseline, `gate init`, `gate doctor`
  - [x] T6.4 Hints

## Plan 03 — Floorplan (repository floorplan)
- [x] M7 — Step `floorplan-diff` (merged 2026-12-21; reviewer and security approved in round 2)
  - [x] T7.1 The step (ADR-024)
  - [x] T7.2 `gate init`, `gate doctor`, hints

## Plan 04 — fsmutate
- [x] M0 — Scaffolding and spikes (merged 2026-12-21; reviewer approved in round 2, security in round 1)
  - [x] T0.1 Projects, packaging, `--help`, `--version`, plan in docs/plan.md
  - [x] T0.2 Fixture Calc with Expecto and xUnit tests
  - [x] T0.3 Spikes (ADR-025)
- [x] M1 — Discovery and mutators (merged 2026-12-21; reviewer and security approved in round 2)
  - [x] T1.1 `Discover` (ADR-026)
  - [x] T1.2 Mutators
  - [x] T1.3 `--dry-run`, with the temporary copy (part of T2.2)
- [x] M2 — Schemata, workspace and build (merged 2026-12-21; both approved in round 1)
  - [x] T2.1 `Schemata` (ADR-027)
  - [x] T2.2 Control module and project changes (the copy is from T1.3)
  - [x] T2.3 `Build` with rollback
- [x] M3 — Test execution (ADR-028; merged 2026-12-21; reviewer approved in round 1, security in round 2)
  - [x] T3.1 Runners
  - [x] T3.2 Run without a mutant, and reachability
  - [x] T3.3 Runs for each mutant
- [x] M4 — `--since`, scoring, outputs, threshold (merged 2026-12-21; both approved in round 1)
  - [x] T4.1 `--since`
  - [x] T4.2 Score and `--threshold`
  - [x] T4.3 Text, JSON and SARIF (ADR-029)
- [x] M5 — Docs, dogfooding, release prep (merged 2026-12-21; reviewer approved in round 2, security in round 1)
  - [x] T5.1 README and docs/fsmutate.md
  - [x] T5.2 CI job `mutants`. A first run by hand on what M1 to M4 changed in the library found that `Text.shorten` and `UserDirectory` had no tests there; they have now.
  - [x] T5.3 Performance check: all of the fixture Calc takes 20 s on the Linux of CI with the exe runner (limit: 3 minutes)
  - [x] T5.4 Tag `fsmutate-v0.1.0` (after M6, on main)
- [x] M6 — Gate runner integration (merged 2026-12-21; both approved in round 1)
  - [x] T6.1 Builtin step `fsmutate`
  - [x] T6.2 Classification (ADR-030)
  - [x] T6.3 Hints

## Follow-ups (non-blocking review findings, ideas)
- Done on 2026-12-22, released in 0.1.2: `gate init --fsharp-analyzers` (ADR-033), CG001 for comments that silence F# analyzers (ADR-034), and the same gates for C# and F# (ADR-035 to ADR-037): `csharp-complexity`, `stryker`, and `gate init` and `gate doctor` for each language.
- A test of the step `stryker` with the real Stryker.NET. It was run by hand (ADR-037), because it takes about a minute and needs a restore.
- Done on 2026-12-24, released in gate 0.4.0: `gate init` sees test projects that git does not track yet.
- Done on 2026-12-23, tagged as gate 0.3.0 on 2026-12-24: only globs in `gate.json` leave projects out of `fsharp-analyzers` (ADR-041). It removes `includeTests`.
- Done on 2026-12-24, released in gate 0.4.0: the step `fsharp-analyzers` reports F# projects that neither the solution nor `exclude` names (GATE050, ADR-042).
- Merged on 2026-12-26, not released: F# files that the build compiles and no analyzer sees are GATE051 (ADR-044). It needs FSharp.CognitiveComplexity.Analyzers 0.2.0, on nuget.org since that day. The attacks were run again with the published package: every hidden file was reported. Both ways of the security review of ADR-042 were tried and worked: a condition that is false for a tool, and a second build through a link.
- Done on 2026-12-24, released in gate 0.4.0: `gate init` leaves out projects and solutions that a link takes out of the repository, and `--fsharp-analyzers` refuses them. Accepted: `git grep` still searches behind such a link, but what it finds is not used. Done on 2026-12-25, not released: `--fsharp-analyzers` finds a project that the solution names through a link that stays inside, and names those that git does not list.
- fsharp-cognitive-complexity: names with the module in the messages, so that functions with the same name in a file can be told apart (ADR-023).
- Floorplan is called Sightlines since 2026-12-23, and the step is `sightlines-diff` (ADR-038), released in gate 0.2.0. Sightlines is on nuget.org since that day, and a test runs the step with version 0.1.1 (ADR-039, ADR-040). AgentGates.ChangeGuard, AgentGates.Gate, AgentGates.FsMutate and FSharp.CognitiveComplexity.Analyzers are published by the owner since 2026-12-22; AgentGates.Core is not published.
- sightlines: its findings should name the module (ADR-024). The other two entries about it are done in Sightlines 0.1.1 (ADR-040).
- A test of the step `fsharp-analyzers` with the real analyzers, which are on nuget.org now (ADR-023). It was run by hand.
- C# "hostile nesting" tests: the 30 s bound cannot fail, because a scan stops at 20 s. Assert that the cases that should finish are not timed out (review of ADR-011).
- Done on 2026-12-24: `packages.lock.json` files, and a restore in locked mode in CI (ADR-043).
- M0 security: integration-test child processes inherit the full environment. Deferred: CI uses no secrets; once `Process.run` (M1) has a minimal-environment option, switch the test helper to it.
- M0 security: CI runs on every branch push. Keep secrets and write scopes out of `ci.yml`; any release workflow must be separate and run only on trusted refs.
- M0 security: temp-dir cleanup failures in the integration test are swallowed (leak only, random names). Accepted.

- The test "cancelling kills the whole process tree" failed twice on the Linux of CI (2026-12-22, aeec839, and 2026-12-24, run 51595057439, only in the step of the gate): the grandchild was still there after 30 s. 3 500 repetitions on such a computer, with and without load and with the other tests of Core beside it, did not fail, so the cause is not known. The test now says what Linux knows about the process: `State: Z` means that it was dead and not reaped yet (then the test is wrong), another state with bit 0x100 in `SigPnd` or `ShdPnd` that it was being killed, and one without it that nothing had killed it (then `killTree` is wrong).
- M1 security: orphaned grandchildren when a child exits normally but leaves pipes open (needs job objects / process groups). See ADR-006.
- M1 security: restrict `Git.exec` to an allow-list once the gate runner's needs are known (plan 05 M4). See ADR-006.
- M1 security (round 5): `canonicalRoot` falls back to a lexically normalized root when `realPath` returns None; make it report an error instead.
- M1 security (round 4): `repoPath` maps '\' to '/' on every platform (fail-closed); git-reported paths must go through `ofGitPath`, never `repoPath`.
- M1 security: callers of `Sarif.read` must map locations through `Paths` and reject failures (plan 05 M1).

- M2 security: about 10 parser threads with 256 MB reserved stacks are untested in memory-limited Linux containers.
- Plan 05 M0: `gate.json` is reported by CG091, also when it sets a weaker `since` or `threshold`.
- Plan 05 M1 security: `since` in `gate.json` can be set to HEAD by the change itself. The change-guard step (M2) must use a base that `gate.json` does not choose, so that CG091 reports this.
- Plan 05 M1 security: `--output` refuses `.git` by its name, not its short name on Windows (`GIT~1`). The person who runs the tool gives this path.
- Plan 05 M1: CG030 reports the test "a valid configuration is still a tool error, because no step can run yet". Steps can run now, so a test for exit code 1 replaced it. The owner let the recommended option be taken (2026-12-20): merge with this one known error, without an exception.
- Plan 05 M2 security: response files (`Directory.Build.rsp`) change how `dotnet build` runs; GATE003 and change-guard report a change of them, and the build step does not pass `-noAutoResponse`, because repositories need them.
- Plan 05 M2, for the README (M6): `--accept-gate-change` is for a person only, and CI has to give `--since` itself.
- Plan 05 M3 security: a changed source file without coverage data is only a note, as the plan asks. A policy setting could make it fail when it is not a test.
- Plan 05 M3: `[ExcludeFromCodeCoverage]` and coverage settings in run settings take lines out of the diff coverage without a word. change-guard could report new ones.
- Plan 05 M2 security: a program that a step leaves running can still write under `.gate` while later steps run (needs job objects or process groups, as in ADR-006).
- Plan 05 M1 security (extra round): the limit for finding paths counts the parts of a directory, not those of the links that it leads through (at most 40). A step can make long chains of links outside of the repository, which then take longer than the limit says.
- Plan 05 M1 security (extra round): `realPath` builds the path again for every part. The worst case within the limit is estimated at 30 s; building it once would avoid that.
- Plan 05 M1 security (round 2): macOS can write a name with composed or decomposed letters (NFC, NFD); findings in such a file are only matched when the tool writes it as git does.
- Plan 05 M0: a `$schema` in `.changeguard.json` that is no text is accepted, unlike in `gate.json`.
- Plan 05 M0: the project with the package tests is named after change-guard but tests gate too.
- M6: a sparse checkout can only be checked with `--head` (ADR-014).
- M2: CG000 can only be excepted for a path (ADR-014); more than 2 000 open `<` in one statement also triggers it.

- `#if` coverage: the limit of 256 combinations was measured on only 12 C# files with `#if` (ADR-011); measure again on larger C# repositories.

- M4: not seen are the removal of `[<Tests>]`, of a test from an Expecto list, of an `[InlineData]` line, and a class that becomes abstract or private (docs/rules/CG030.md).
- M4 security (S12, for M6): equal test findings are numbered in source order, so an `allow` entry cannot tell two tests with the same identity apart.
- M5: `packages.config` and `nuget.config` sources are not read; see docs/rules CG034 and CG040.
- M5: run the tests on net8.0 too before a push: its `RegexOptions.NonBacktracking` refuses larger patterns than net10.0 does.

## Notes for the next session
- FCS must be called with `Async.StartImmediateAsTask` from `onParserThread`, or it parses on a small stack (ADR-010).
- Run the hostile-input tests with `DOTNET_GCHeapHardLimit=0x100000000` when changing the limits, so that a mistake cannot exhaust the machine's memory.
- The tool-install integration test packs with `--no-build`: build the whole solution in the same configuration first.
- Expecto is 10.2.3 (ADR-003); FCS must be 43.13.405 to match FSharp.Core 10.1.405 (ADR-002).
