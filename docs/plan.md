# 01 — Change guard (`change-guard`)

**Repo:** `agent-gates` (this plan also creates the repo and the shared library `AgentGates.Core`).
**Read first:** `00-shared-workflow.md`.
**Package:** `AgentGates.ChangeGuard` · **Command:** `dotnet change-guard` · **Rule prefix:** `CG`

---

## 1. Purpose

Analyze only the **change** between a base (default: merge-base with `main`) and the current working tree, and flag edits that make code *look* healthier without making it healthier: new warning suppressions, escape hatches, removed/skipped/weakened tests, new dependencies, edits to quality-gate config, and edits spread far outside the task.

**Unique selling point:** analyzers judge the code as it is; change guard judges what the change *did*. A `#pragma warning disable` is valid C#, so no analyzer flags it; adding one in an agent's diff is a red flag. It ships with a rule set built for agent behaviour in C# and F#, with no rules to write.

**Value:** catches the most common way agents "succeed" — silencing the problem — in about a second, on every iteration.

## 2. Scope

**In v1:** C# (`.cs`), F# (`.fs`, `.fsi`, `.fsx`), MSBuild files (`*.csproj`, `*.fsproj`, `*.props`, `*.targets`, `Directory.Packages.props`), `.editorconfig`, `.globalconfig`, `.changeguard.json`, `gate.json`, `.github/workflows/*`.
**Not in v1:** semantic (type-checked) analysis, VB.NET, Razor, auto-fix, IDE integration.

## 3. Pre-made decisions

| Topic | Decision |
|---|---|
| Parsing C# | `Microsoft.CodeAnalysis.CSharp` **syntax only** (`CSharpSyntaxTree.ParseText`), no compilation, no semantic model. |
| Parsing F# | `FSharp.Compiler.Service` **untyped** parse only (`FSharpChecker.ParseFile`), no type checking. |
| Parsing MSBuild | `System.Xml.Linq`, no MSBuild evaluation. |
| Git | Shell out to `git` through the hardened runner in `AgentGates.Core` (00 §12.2). No LibGit2Sharp (native dependency, different config semantics). |
| Head state | Default: **working tree including untracked files** (respecting `.gitignore`), so it works inside an agent's loop before committing. `--head <ref>` analyzes a commit instead. |
| Base | Default `--since main`; the tool uses `git merge-base <since> HEAD`. |
| "New" occurrence | An occurrence is new when it lies on an **added line** *and* the count of `(rule, normalized snippet)` across all changed files is higher in head than in base. Moving code between files is therefore not flagged; duplicating it is. |
| Removal rules | Count-based across all changed files, matched by **test identity** (§6.4), not by file. |
| Allowing exceptions | Only through `.changeguard.json` `allow` entries. **No inline "allow" comments** (agents would add them). Any change to `.changeguard.json` is itself an error (CG090) unless the human passes `--accept-config-change`. |
| Globs | `Microsoft.Extensions.FileSystemGlobbing`. |

## 4. Trust model

Change guard **reads** the repository and runs `git`. It never builds, restores, evaluates MSBuild or executes repository content. All git calls use the hardened runner. This is the strict default from 00 §12.1; the security reviewer should treat any path to code execution as blocking.

## 5. CLI

```
dotnet change-guard [options]

  --since <ref>              Base ref; merge-base with HEAD is used (default: main)
  --head <ref>               Analyze this commit instead of the working tree
  --repo <path>              Repository root (default: discovered from cwd)
  --config <path>            Config file (default: <repo>/.changeguard.json if present)
  --format text|json|sarif   Output format (default: text)
  --output <path>            Write output to file instead of stdout
  --fail-on error|warning    Exit 1 at this severity or above (default: error)
  --scope <glob>             Expected area of change; repeatable. Enables CG050.
  --accept-config-change     Human acknowledgement that .changeguard.json changed (disables CG090)
  --list-rules               Print all rules with default severity and exit
  --explain <ruleId>         Print docs/rules/<ruleId>.md content and exit
```

Exit codes per 00 §10: `0` clean, `1` findings at/above `--fail-on`, `2` tool error.

## 6. Rules

Default severities: **E** = error, **W** = warning, **N** = note. All configurable except CG090.

### 6.1 Suppressions and gate config

| ID | Sev | Detects |
|---|---|---|
| CG001 | E | New `#pragma warning disable` (C#) or `#nowarn` (F#). |
| CG002 | E | New `[SuppressMessage]` / `[<SuppressMessage>]` attribute, or `[assembly: SuppressMessage]`. |
| CG003 | E | MSBuild: new or extended `NoWarn`, `WarningsNotAsErrors`; `TreatWarningsAsErrors` set to false; `Nullable` changed from `enable`; `AnalysisLevel`/`AnalysisMode` lowered; `EnableNETAnalyzers`/`RunAnalyzers` set false; `<WarnOn>` reduced. |
| CG004 | E | `.editorconfig`/`.globalconfig`: added or changed `dotnet_diagnostic.<ID>.severity` to `none`, `silent` or `suggestion`, or `dotnet_analyzer_diagnostic.*.severity` lowered. |
| CG005 | W | New `<NoWarn>` on a single `PackageReference` or `ProjectReference`. |
| CG090 | E | `.changeguard.json` changed (cannot be disabled; only `--accept-config-change`). |
| CG091 | E | `gate.json` changed. |
| CG092 | W | `.github/workflows/*` changed. |

### 6.2 C# escape hatches (syntax only)

| ID | Sev | Detects |
|---|---|---|
| CG010 | W | Null-forgiving operator `x!` (`SuppressNullableWarningExpression`). |
| CG011 | W | `dynamic` used as a type. |
| CG012 | E | Sync-over-async: `.Result`, `.Wait()`, `.GetAwaiter().GetResult()` on any expression (syntactic, may false-positive on non-Task `.Result`; document it). |
| CG013 | E | `async void` methods, except signatures `(object sender, *EventArgs e)`. |
| CG014 | E | Empty `catch` block, or `catch { }`/`catch (Exception)` whose body is empty or only a comment. |
| CG015 | W | `#nullable disable` added. |

### 6.3 F# escape hatches (untyped AST)

| ID | Sev | Detects |
|---|---|---|
| CG020 | E | `Unchecked.defaultof<_>` / `Unchecked.defaultof`. |
| CG021 | W | Downcasts: `:?>`, `downcast`, `unbox`. |
| CG022 | W | `let mutable` / `mutable` record fields. |
| CG023 | N | `failwith`, `failwithf`, `invalidOp`, `invalidArg`, `raise` outside test projects. Configure `paths` to raise severity for domain code. |
| CG024 | W | `obj` in a type annotation, or `box`. |
| CG025 | E | Pattern match made non-exhaustive on purpose: new wildcard `| _ ->` case whose body is `()`, `failwith …`, or `Unchecked.defaultof` in a match that had no wildcard in base. |

### 6.4 Test integrity

**Test files:** files in projects matching `testProjects` globs (default: `tests/**`, `**/*.Tests/**`, `**/*.Test/**`, `**/*Tests.fsproj` dirs).

**Test identity:**
- C#: `Namespace.Class.Method` for methods with `[Fact]`, `[Theory]`, `[Test]`, `[TestCase]`, `[TestCaseSource]`, `[TestMethod]`, `[DataTestMethod]`.
- F# attribute style: module path + binding name for `let`/`member` with the same attributes.
- Expecto: enclosing module path + test name string literal for `testCase`, `testCaseAsync`, `testCaseTask`, `testProperty`, `testPropertyWithConfig`, `testTheory`, and `test "name" { }` / `testAsync` / `testTask` CEs. Names built with `sprintf`/interpolation: use the literal parts plus `*` (document the limitation).

| ID | Sev | Detects |
|---|---|---|
| CG030 | E | Test removed (identity in base, absent in head across the whole repo — search unchanged files too by parsing test files under `testProjects`). |
| CG031 | E | Test skipped/pending: `Skip =` added to `[Fact]`/`[Theory]`, `[Ignore]`, `[Explicit]`, `Assert.Skip`, Expecto `ptestCase`/`ptestList`/`ptest…`, `Tests.skiptest`. |
| CG032 | E | Test focused (runs only some tests): Expecto `ftestCase`, `ftestList` and other `ftest…` forms. Expecto only in v1. |
| CG033 | W | Assertion count of an existing test decreased. |
| CG034 | E | Test file deleted (file under `testProjects` with status D and no rename). |
| CG035 | E | Existing test now has **zero** assertions (had ≥1 in base). |
| CG036 | W | New test with zero assertions. |

**Assertion patterns** (configurable, defaults): call expressions whose callee text matches
`Assert.*`, `*.Should()*` (FluentAssertions), `*.ShouldBe*`/`*.Should*` (Shouldly), `Expect.*` (Expecto), `test <@ … @>` / `check <@ … @>` (Unquote), `should` (FsUnit), `Verify(*)`/`Verifier.Verify*` (Verify). Count = number of matching call sites inside the test body (nested functions included).

### 6.5 Dependencies

| ID | Sev | Detects |
|---|---|---|
| CG040 | W | New `PackageReference`/`PackageVersion`/`GlobalPackageReference`. Message includes package id and version. |
| CG041 | W | Package version downgraded. |
| CG042 | W | New `ProjectReference` (architecture change). |

### 6.6 Shape of the change

| ID | Sev | Detects |
|---|---|---|
| CG050 | W | Files changed outside `--scope` globs (only when `--scope` is given). One finding listing up to 20 paths. |
| CG051 | W | Diff larger than `diff.maxFiles` (default 25) or `diff.maxChangedLines` (default 800). |
| CG060 | N | `TODO`, `FIXME`, `HACK`, `XXX` added in a comment. |
| CG061 | W | Commented-out code added: ≥3 consecutive added comment lines where ≥60% of lines parse as code by a cheap heuristic (ends with `;`, `{`, `}`, contains `=>`, `let `, `|>`, `return `, `var `). |

## 7. Architecture

```
src/AgentGates.Core/              (shared, packable as AgentGates.Core)
  Text.fs          sanitizeForTerminal, normalizeWhitespace, line splitting (LF/CRLF)
  Paths.fs         RepoPath type (repo-relative, '/'), canonicalize + containment checks
  Process.fs       run : ProcessSpec -> Async<Result<ProcessResult, ProcessError>>  (ArgumentList, timeout, tree kill, output cap, minimal env option)
  Git.fs           hardened git: repoRoot, mergeBase, nameStatus, unifiedDiff, showFile, untrackedFiles, isTracked
  Diff.fs          pure unified-diff parser -> FileChange list
  Findings.fs      Severity, Location, Finding, fingerprint
  Sarif.fs         write (SARIF 2.1.0) and tolerant read
  Globs.fs         wrapper over FileSystemGlobbing
  Config.fs        strict JSON loading helpers
src/AgentGates.ChangeGuard/
  Model.fs         Occurrence, TestInfo, Snapshot (base/head per file)
  Collect.fs       IO shell: builds base/head snapshots from git + working tree
  CSharpScan.fs    pure: source text -> Occurrence list / TestInfo list
  FSharpScan.fs    pure: source text -> Occurrence list / TestInfo list
  MsBuildScan.fs   pure
  EditorConfigScan.fs pure
  Rules.fs         pure: (base snapshot, head snapshot, FileChange list, config) -> Finding list
  Report.fs        text/json rendering (sarif via Core)
  Cli.fs           Argu, wiring, exit codes
tests/AgentGates.Core.Tests/
tests/AgentGates.ChangeGuard.Tests/
  fixtures/        small source files per rule (trigger + non-trigger)
  golden/
```

### Core types (starting point — adjust in an ADR if needed)

```fsharp
type Severity = Error | Warning | Note

type Location =
    { Path: string            // repo-relative, '/'
      StartLine: int; StartColumn: int
      EndLine: int; EndColumn: int }

type Finding =
    { Tool: string            // "change-guard"
      RuleId: string          // "CG010"
      Severity: Severity
      Message: string
      Location: Location option
      Fingerprint: string     // stable across line shifts
      Properties: Map<string, string> }

type FileStatus = Added | Modified | Deleted | Renamed of oldPath: string

type FileChange =
    { Path: string; Status: FileStatus
      AddedLines: Set<int>    // head line numbers
      RemovedLines: Set<int> } // base line numbers

// ChangeGuard
type Occurrence =
    { RuleId: string; Path: string; Location: Location
      Snippet: string          // normalized text of the construct
      EnclosingSymbol: string } // e.g. "MyNs.TokenService.Validate" or "Auth.Session.validate"
```

**Fingerprint:** first 16 hex chars of SHA-256 over `tool|ruleId|path|enclosingSymbol|normalizedSnippet`. Line numbers are **not** part of it. Written to SARIF `partialFingerprints["agentGates/v1"]`.

### Data flow

1. `Git.repoRoot`, `Git.mergeBase since HEAD`.
2. Changed files: `git diff --no-ext-diff --no-textconv -M --name-status <base>` (vs working tree) + untracked files (status Added). With `--head`, diff `<base> <head>`.
3. Line maps: `git diff --no-ext-diff --no-textconv -M --unified=0 <base> -- <files>`; untracked files: every line added.
4. Snapshots: base text via `git show <base>:<path>`; head text from disk (or `git show <head>:<path>`). Skip files > 2 MB (CG-level `Note`: "skipped large file").
5. Scan base and head texts → occurrences and tests.
6. For CG030 (test removed), also scan *unchanged* test files in head so that a test moved to an unchanged file is not reported. Cap: 5 000 test files.
7. `Rules.evaluate` → findings → apply config (severity overrides, allow list) → render.

## 8. Configuration (`.changeguard.json`)

```json
{
  "testProjects": ["tests/**"],
  "rules": {
    "CG022": "off",
    "CG023": { "severity": "warning", "paths": ["src/Domain/**"] }
  },
  "allow": [
    { "rule": "CG010", "path": "src/Interop/Native.cs", "reason": "P/Invoke out-params are definitely assigned" }
  ],
  "assertionPatterns": { "add": ["Snapshot.Match*"], "remove": [] },
  "diff": { "maxFiles": 25, "maxChangedLines": 800 }
}
```

- Strict parsing: unknown properties → exit 2 with a clear message.
- `allow` entries require `reason`; they apply to occurrences of that rule in that path (glob allowed).
- Publish a JSON schema at `schemas/changeguard.schema.json` and reference it in docs.

## 9. Output

**Text** (default; one line per finding, then a summary; control characters stripped):
```
✗ CG001 src/Auth/TokenService.cs:42:1  new suppression: #pragma warning disable CS8602
✗ CG030 tests/Auth.Tests/TokenTests.fs  test removed: Auth.Tests.Token."rejects expired token"
⚠ CG040 src/Auth/Auth.fsproj:14  new dependency: Newtonsoft.Json 13.0.3
⚠ CG050 diff spread: 9 of 14 changed files are outside scope src/Auth/**
3 errors, 2 warnings, 0 notes (base 4f2a91c = merge-base of main)
```
Use ASCII fallbacks (`E`/`W`/`N`) when stdout is redirected or `NO_COLOR`/`TERM=dumb` is set.

**JSON:** `{ "tool": "change-guard", "version": "…", "base": "<sha>", "head": "<sha|working-tree>", "findings": [Finding…], "summary": {…} }`.

**SARIF 2.1.0:** one run, `tool.driver.rules` with ID, short description, `helpUri` to `docs/rules/<ID>.md` on GitHub, default level; results with `partialFingerprints`.

## 10. Milestones

### M0 — Scaffolding
Tasks:
- T0.1 Create `agent-gates` repo layout per 00 §1–2: sln, Core + ChangeGuard projects, test projects, `global.json`, `Directory.Build.props`, `Directory.Packages.props`, tool manifest with Fantomas, LICENSE (MIT), README stub, `docs/plan.md` (this file), `docs/00-shared-workflow.md`, `CLAUDE.md`, `PROGRESS.md`, `DECISIONS.md`, `.claude/agents/*`.
- T0.2 CI workflow per 00 §13.
- T0.3 `change-guard --help` and `--version` work; tool packs and runs as a local tool from a local feed in a test.
- T0.4 Bootstrap `main` before branching: in an empty repo, commit only `README.md`, `LICENSE`, `.gitignore`, `docs/plan.md` and `docs/00-shared-workflow.md` directly on `main`, create the private GitHub repo and push. Then do T0.1–T0.3 on branch `m0-scaffolding` and finish M0 with the normal review and merge (reviewers focus on CI permissions, build settings and packaging).

Acceptance:
- `dotnet build`, `dotnet test` (one smoke test per project), `dotnet fantomas --check .`, `dotnet pack` all pass on Windows and Linux in CI.
- `dotnet change-guard --version` prints the MinVer version when installed from the packed nupkg (integration test installs into a temp tool manifest using a local folder feed).

### M1 — Core library
Tasks:
- T1.1 `Process.run`: ArgumentList only, timeout + tree kill, stdout/stderr caps, optional minimal environment.
- T1.2 `Git` hardened runner exactly per 00 §12.2, plus the functions listed in §7.
- T1.3 `Diff.parse` for `--unified=0` output: added/removed line sets, renames, binary files (marked, no lines), `\ No newline at end of file`, file names with spaces/Unicode (handle git's quoted paths with octal escapes).
- T1.4 `Findings`, fingerprint, `Sarif.write` + tolerant `Sarif.read`.
- T1.5 `Paths` (canonicalize, containment, symlink escape detection) and `Text.sanitizeForTerminal`.
- T1.6 `FixtureRepo` test helper (00 §11).

Acceptance:
- Property test: for random line edits applied to random text, `Diff.parse` of the real `git diff` output reproduces exactly the edited line numbers (FsCheck, ≥200 cases, using `FixtureRepo`).
- Test: a fixture repo with a malicious `.git/config` (`core.fsmonitor = "touch pwned"`, `diff.external`, a `textconv` driver in `.gitattributes`, a `pre-commit` hook) — running every `Git.*` function creates no `pwned` file and runs no hook.
- Test: refs `-x`, `--output=/tmp/x` are rejected with a typed error.
- Test: `Process.run` with a command that sleeps past the timeout returns `Timeout` and leaves no child process (check by PID on both OSes).
- Test: SARIF output validates against the SARIF 2.1.0 JSON schema (vendor the schema file into `tests/schemas/`; validate with `JsonSchema.Net`).
- Test: `Paths` rejects `../`, absolute paths outside root, and a symlink pointing outside root.

### M2 — Rule engine and C# rules
Tasks:
- T2.1 `Model`, `Collect` (snapshots from git/working tree), `Rules.evaluate` skeleton with the "new occurrence" logic from §3.
- T2.2 `CSharpScan` for CG001, CG002, CG010–CG015.
- T2.3 Text renderer + `--format json`.
- T2.4 `docs/rules/` for each implemented rule.

Acceptance:
- For each rule: a fixture where the construct is **added** → 1 finding at the right line/column; **pre-existing and untouched** → 0; **moved to another file** → 0; **duplicated** → 1; **removed** → 0.
- CG013 does not fire for `async void OnClick(object sender, EventArgs e)`.
- CG012 fires for `task.Result`, `task.Wait()`, `task.GetAwaiter().GetResult()`; documented false-positive case has a test asserting current behaviour.
- Fingerprint of a finding is unchanged when 10 lines are inserted above it.
- End-to-end test via `FixtureRepo` + CLI returns exit code 1 with an error, 0 with only warnings (default `--fail-on error`), 1 with warnings under `--fail-on warning`.

### M3 — F# rules
Tasks:
- T3.1 **Spike:** current FCS API for `FSharpChecker.Create`, `GetParsingOptionsFromCommandLineArgs`/`ParseFile` for `.fs`, `.fsi`, `.fsx` without a project; record in ADR.
- T3.2 `FSharpScan` for CG001 (`#nowarn`, including `#nowarn "3370"` and multi-code forms), CG002, CG020–CG025.
- T3.3 Enclosing-symbol computation for F# (module path + binding name, nested modules, types with members).

Acceptance:
- Same add/untouched/move/duplicate/remove fixture set as M2 for each F# rule.
- CG025 fires only when the match had no wildcard in base and the new wildcard body is `()`, `failwith …` or `Unchecked.defaultof`; does not fire for a wildcard returning a real value.
- Parse errors in a file produce a single `Note` finding ("could not parse, skipped") and do not crash the run.
- A 5 000-line F# file parses and scans in < 1 s on CI (measured in test, generous budget 3 s on Windows CI).

### M4 — Test integrity
Tasks:
- T4.1 Test discovery for C# (attributes) and F# (attributes + Expecto forms) → `TestInfo { Identity; Path; Location; AssertionCount; Skipped; Focused }`.
- T4.2 Rules CG030–CG036 with repo-wide identity matching (§7 step 6).
- T4.3 Assertion patterns from config.

Acceptance:
- Test renamed (identity change) → CG030 for old name **and** shows as new test (no CG036 if it has assertions). Document that renames look like remove+add.
- Test moved to another (unchanged or changed) file → no CG030.
- `[Fact]` → `[Fact(Skip = "flaky")]` → CG031. `testCase` → `ptestCase` → CG031. `testCase` → `ftestCase` → CG032.
- Test with 3 `Assert.Equal` → 1 → CG033; → 0 → CG035 (and not also CG033).
- Deleted test file → CG034 plus CG030 per test it contained (both, intentionally; summary line groups them).
- Expecto test names built with `$"…{x}"` are matched by their literal parts (test documents this).

### M5 — MSBuild, editorconfig, dependencies, change shape
Tasks:
- T5.1 `MsBuildScan` for CG003, CG005, CG040–CG042 (handle `Condition` attributes by reporting the element regardless of condition).
- T5.2 `EditorConfigScan` for CG004 (section-aware: track which glob section a key is in).
- T5.3 CG050, CG051, CG060, CG061.
- T5.4 CG090–CG092 and `--accept-config-change`.

Acceptance:
- `<NoWarn>$(NoWarn);CS8602</NoWarn>` added → CG003 naming `CS8602`. `TreatWarningsAsErrors` true→false → CG003. Unchanged NoWarn → nothing.
- `dotnet_diagnostic.CA2007.severity = none` added → CG004; changed from `error` to `warning` → no finding (only `none/silent/suggestion` count).
- Package `X 2.0.0` → `1.9.0` in `Directory.Packages.props` → CG041.
- `.changeguard.json` modified → CG090 error even if the config itself sets `"CG090": "off"` (test this exact attack).
- CG061 fires on 3 added lines of commented-out C# and does not fire on a 3-line prose comment.

### M6 — Config, SARIF, polish, release prep
Tasks:
- T6.1 Config loading with strict schema, `allow` with mandatory `reason`, severity overrides, publish JSON schema.
- T6.2 `--format sarif`, `--output`, `--list-rules`, `--explain`.
- T6.3 README: install, quick start, agent integration (Claude Code hook snippet running `dotnet change-guard --since main` after edits, CLAUDE.md line, GitHub Actions snippet), rule table, limitations.
- T6.4 **Dogfood:** add `dotnet change-guard --since origin/main` to this repo's CI for branch pushes (non-main), and to the fast checks in `CLAUDE.md`.
- T6.5 Performance test (below).
- T6.6 Tag `core-v0.1.0` and `change-guard-v0.1.0` after merge (00 §6.3).

Acceptance:
- `--list-rules` output lists every rule ID from §6 that is implemented, with severity; a test asserts the list equals the set of files in `docs/rules/`.
- Config with unknown property → exit 2 and message naming the property.
- `allow` without `reason` → exit 2.
- Golden-file tests for text, JSON and SARIF output of a fixture repo with ≥1 finding of each severity.
- Performance: fixture with 50 changed files / 5 000 changed lines completes in < 5 s on CI Linux (measured, test fails above 10 s to avoid flakiness).
- CI on the branch runs change-guard against itself and passes.

## 11. Definition of done (v1)

All milestones merged; tags pushed; README complete; every rule has docs and add/untouched/move/duplicate/remove tests; CI green on Windows and Linux for net8.0 and net10.0; change guard runs in this repo's own CI.

## 12. Future work (not v1)

Semantic mode with a compilation (e.g. distinguish `Task.Result` from other `.Result`), C# `BannedApiAnalyzers`-style configurable banned API list across both languages, Razor/VB, PR comment output, `--since` auto-detection from CI environment variables.

---

# 05 — Gate runner (`gate`)

**Repo:** `agent-gates` (after plan 01 is merged; uses `AgentGates.Core`).
**Read first:** `00-shared-workflow.md`.
**Package:** `AgentGates.Gate` · **Command:** `dotnet gate` · **Rule prefix for its own findings:** `GATE`

---

## 1. Purpose

One command that runs the quality tools for a .NET repository (existing ones plus change guard, the F# complexity analyzers, Floorplan and fsmutate), merges their findings, compares them with a **baseline from `main`**, and writes one compact report an agent can act on. Two modes: `--fast` for every iteration, `--full` before a task is reported done.

**Unique selling point:** local, file-configured, C# *and* F#, and it only fails on **regressions** ("new or worsened compared to main"), so it works on legacy code from day one without a cleanup project. SonarQube's "new code" gate is the closest equivalent, but it needs a server and does not support F#. The report is designed for an agent to fix against, not for a dashboard.

**Value:** turns "write high-quality code" from a sentence in a prompt into a loop the agent can run, read and fix against.

## 2. Scope

**In v1:** step orchestration; builtin steps `build`, `format`, `test`, `diff-coverage`, `change-guard`, `nuget-audit`; generic `command` steps that produce SARIF; baseline via git worktree with cache; regression classification; outputs `agent` (JSON), `text`, `sarif`, `markdown`; subcommands `init`, `explain`, `doctor`.
**Later (integration milestones in plans 02–04):** builtins `fsharp-analyzers`, `floorplan-diff`, `fsmutate`.
**Not in v1:** parallel step execution, remote caching, PR comments via API, a web UI.

## 3. Pre-made decisions

| Topic | Decision |
|---|---|
| Build findings | Run `dotnet build -bl:<tmp>/build.binlog` and read the binlog with **MSBuild.StructuredLogger** (works for C# and F# diagnostics alike). No stdout regex parsing. |
| Format | `dotnet format --verify-no-changes --report <tmp>` (C#) and `dotnet fantomas --check` (F#), each only if the repo has files of that language. |
| Tests | `dotnet test --no-build` with TRX logger and `--collect "XPlat Code Coverage"` (coverlet collector, Cobertura). **Spike** first: .NET 10's `dotnet test` can run in Microsoft.Testing.Platform mode; support the VSTest mode in v1 and detect MTP (via `global.json` `test.runner`) with a clear "not supported yet" error. |
| Diff coverage | Implemented in-tool from Cobertura + `AgentGates.Core.Diff` (no Python `diff-cover`). |
| Baseline | `git worktree add` of the merge-base into a temp directory, run the **baselineable** steps there: `build`, `format`, `fsharp-analyzers`, and `command` steps marked `baseline: true`. (`change-guard` is diff-based and needs no baseline run. `floorplan-diff` reuses the same worktree to run `floorplan analyze` on the base; see §11.) Never run tests or mutation testing on the baseline. |
| Baseline cache | `%LOCALAPPDATA%/agent-gates/baselines/` (Windows) or `$XDG_CACHE_HOME/agent-gates/baselines/` (default `~/.cache/…`). Key: SHA-256 of `mergeBaseSha + gate.json content + gate version + versions of each step's tool`. |
| Matching | By fingerprint (SARIF `partialFingerprints`, else a computed fallback). Metric findings compare values (§7). |
| Execution | Sequential in config order, with `dependsOn`. No shell; `AgentGates.Core.Process` for everything. |
| Config | `gate.json` at repo root, strict JSON, JSON schema published. |

## 4. Trust model

The gate runner **builds and tests** the repository (and the baseline worktree), which executes repository-controlled code (MSBuild targets, tests, analyzers). It runs `command` steps from `gate.json`, which is repository content. This is the same trust as running `dotnet build`/`dotnet test`; the README must say so prominently.

Within that model, the security reviewer must still check: no shell invocation; argument injection impossible through config values; worktree created in a temp dir and always removed; the baseline cache cannot be poisoned across repos (key includes repo identity: the absolute path of the repo root's `.git` dir hashed, plus remote URL if present); environment variables never appear in reports; output files written only under the repo's `.gate/` dir or an explicit `--output`.

## 5. CLI

```
dotnet gate [--fast | --full] [options]       (default: --fast)
  --since <ref>               Base for diff and baseline (default: main)
  --format agent|text|sarif|markdown          (default: text; 'agent' = compact JSON)
  --output <path>             Write report to file (default stdout); SARIF also always written to .gate/last.sarif
  --no-baseline               Skip worktree baseline; classify by changed lines only (§7.3)
  --refresh-baseline          Ignore cache for the baseline
  --only <stepId>             Run one step (repeatable)
  --max-findings <n>          Cap findings listed in agent/text output (default 50)
  --config <path>             Default: <repo>/gate.json

dotnet gate init              Write a starter gate.json for this repo and print suggested tool installs
dotnet gate explain <ruleId>  Print how to fix a rule (from step rule metadata or builtin docs)
dotnet gate doctor            Check git, SDKs, configured tools, config validity
```

Exit codes: `0` no regressions, `1` regressions (or a failed step that has no baseline semantics, like tests), `2` tool/config error.

## 6. Configuration (`gate.json`)

```json
{
  "solution": "MySolution.sln",
  "since": "main",
  "steps": [
    { "id": "build",          "builtin": "build",          "modes": ["fast", "full"] },
    { "id": "format",         "builtin": "format",         "modes": ["fast", "full"] },
    { "id": "change-guard",   "builtin": "change-guard",   "modes": ["fast", "full"], "args": ["--scope", "src/Auth/**"] },
    { "id": "test",           "builtin": "test",           "modes": ["full"], "dependsOn": ["build"] },
    { "id": "diff-coverage",  "builtin": "diff-coverage",  "modes": ["full"], "dependsOn": ["test"], "threshold": 80 },
    { "id": "nuget-audit",    "builtin": "nuget-audit",    "modes": ["full"] },
    { "id": "arch",           "command": "dotnet", "args": ["run", "--project", "tools/ArchRules", "--", "--sarif", "{out}/arch.sarif"],
      "produces": { "sarif": "{out}/arch.sarif" }, "modes": ["full"], "baseline": false, "timeoutSeconds": 300 }
  ],
  "policy": {
    "failOn": "error",
    "newCode": { "diffCoverage": 80, "mutationScore": 70 },
    "legacy": "count-only"
  }
}
```

- `{out}` is replaced by the step's output dir (`.gate/run/<stepId>/`); it is the **only** placeholder; no environment-variable expansion.
- `args` are passed as-is to `ArgumentList`.
- Unknown properties → exit 2.
- `.gate/` is added to `.gitignore` by `gate init`.

## 7. Classification

Every step produces `Finding list` (Core type) plus optional `Metrics`. Each finding gets a class:

### 7.1 With a baseline
- **new** — fingerprint not in baseline → regression.
- **worsened** — same fingerprint, finding carries `properties["metric.value"]` and `properties["metric.direction"]` (`higher-is-worse` or `lower-is-worse`), and the value got worse → regression. Message shows both values ("23, was 12 on main").
- **legacy** — present in baseline, not worse → not a regression; counted only.
- **fixed** — in baseline, absent now → counted (reported as positive news).

### 7.2 Steps without baseline semantics
- `test`: any failing test is a regression (tests must pass, period). Report test name, first assertion message, file:line from TRX stack trace when available.
- `diff-coverage`: coverage of changed coverable lines below threshold → one regression finding listing uncovered line ranges per file (max 10 files, ranges collapsed like `42-47, 51`).
- `change-guard`: already diff-based; its errors/warnings map directly (errors are regressions; warnings are regressions only when `failOn` is `warning`).
- `nuget-audit`: vulnerabilities in packages are regressions if the package/version was introduced or changed in the diff, legacy otherwise (compare with `Directory.Packages.props`/project files at base).

### 7.3 `--no-baseline`
A finding is a regression when its location is on an added line of the diff (Core `Diff`), legacy otherwise. Findings without a location are legacy. The report states that the fallback was used.

### 7.4 Fallback fingerprint
If a SARIF result has no `partialFingerprints`: SHA-256 of `tool|ruleId|path|message-with-digits-removed`, first 16 hex chars. Document that this is less stable.

## 8. Output

### Agent format (`--format agent`)
```json
{
  "result": "fail",
  "mode": "fast",
  "base": "4f2a91c",
  "regressions": [
    { "step": "change-guard", "rule": "CG001", "severity": "error",
      "file": "src/Auth/TokenService.cs", "line": 42,
      "message": "new suppression: #pragma warning disable CS8602",
      "fix": "Remove the pragma and fix the nullable warning at the flagged expression. Run `dotnet gate explain CG001`." },
    { "step": "fsharp-analyzers", "rule": "FCC001", "severity": "warning",
      "file": "src/Auth/Session.fs", "line": 88,
      "message": "Cognitive complexity 23 > 15 (was 12 on main)" }
  ],
  "failedSteps": [],
  "counts": { "regressions": 2, "legacy": 214, "fixed": 3 },
  "truncated": 0,
  "next": "Fix regressions in order. Do not suppress warnings or edit gate.json."
}
```
- Sorted: errors first, then by file, then line. Capped by `--max-findings`; `truncated` says how many were cut.
- `fix` comes from a per-rule hint table (builtins and change-guard rules) or the SARIF rule's `help.text` (first 300 chars).
- Legacy findings are **never** listed, only counted.
- Messages pass through `Text.sanitizeForTerminal`.

### Text, SARIF, markdown
- Text: same content, human layout, one line per regression, step timing table at the end.
- SARIF: all runs from all steps merged into one SARIF log, each result tagged with `properties.gateClass` (`new|worsened|legacy|fixed`). Always written to `.gate/last.sarif`.
- Markdown: summary table + regressions list; if `GITHUB_STEP_SUMMARY` is set, also append there.

## 9. Architecture

```
src/AgentGates.Gate/
  Config.fs         gate.json types, strict load, validation (unique ids, dependsOn exists, no cycles)
  Steps/
    Step.fs         type Step = { Id; Run: StepContext -> Async<Result<StepResult, StepError>> }
    Build.fs        dotnet build + binlog reader
    Format.fs       dotnet format report + fantomas --check
    Test.fs         dotnet test, TRX parse, cobertura collection
    DiffCoverage.fs pure: cobertura + diff -> coverage result
    ChangeGuard.fs  runs `dotnet change-guard --format sarif`
    NugetAudit.fs   `dotnet list package --vulnerable --include-transitive --format json`
    Command.fs      generic command + SARIF ingestion
  Baseline.fs       worktree lifecycle, cache read/write
  Classify.fs       pure: (current findings, baseline findings, diff, policy) -> classified
  Report.fs         agent/text/markdown renderers
  Hints.fs          per-rule fix hints
  Init.fs, Doctor.fs, Explain.fs
  Cli.fs
tests/AgentGates.Gate.Tests/
  fixtures/         tiny C# and F# solutions (one project each + one test project)
  golden/
```

Pure modules: `Classify`, `DiffCoverage`, `Report`, `Config` validation, binlog→Finding mapping (given parsed records). IO: step runners, `Baseline`, `Cli`.

## 10. Milestones

### M0 — Skeleton
- T0.1 Add `AgentGates.Gate` project and tests to the `agent-gates` solution; tool packaging; `gate --help`, `--version`.
- T0.2 `gate.json` types, strict loading, validation, JSON schema at `schemas/gate.schema.json`.
- T0.3 Update `docs/plan.md` to include this plan (append; keep plan 01).

Acceptance:
- Config validation tests: duplicate step id, unknown `dependsOn`, dependency cycle, unknown property, unknown builtin → exit 2 with a message naming the problem.
- `{out}` is the only expanded placeholder: a test with `"args": ["$HOME", "%PATH%", "{other}"]` passes them literally.

### M1 — Step runner, command steps, SARIF ingestion, basic report
- T1.1 Sequential runner honoring `modes`, `dependsOn` (skip dependents of failed steps, report them as `skipped`), per-step timeout (default 600 s), timing.
- T1.2 `command` steps via `Process.run`, SARIF ingestion via `Sarif.read`.
- T1.3 Text and agent renderers, without baseline (all findings classified by §7.3 using the diff).

Acceptance:
- A `command` step whose executable does not exist → step `failed` with a clear error and exit 1 (a failed step counts as a regression); other independent steps still run.
- Timeout kills the process tree (test with a sleeping child that spawns a grandchild).
- Malformed SARIF from a step → step `failed` with "could not read SARIF", no crash.
- Golden tests for agent and text output.

### M2 — Builtins: build, format, change-guard
- T2.1 **Spike:** MSBuild.StructuredLogger API for reading warnings/errors (code, file, line, column, project) from a binlog produced by .NET 8 and .NET 10 SDKs; record in ADR.
- T2.2 `build` step: findings from binlog; build failure without diagnostics (e.g. restore failure) → one `GATE001` error with the last 20 lines of output.
- T2.3 `format` step for C# and F#, only for detected languages; findings per file (`GATE010` "file not formatted"; location = file only).
- T2.4 `change-guard` step (calls the installed tool; if missing, `GATE002` error with install command).

Acceptance:
- Fixture C# solution with one CS8602 warning (warnings not as errors) → 1 build finding with correct file/line/column/code. Same for an F# FS0025 incomplete-match warning.
- Fixture with an unformatted `.fs` file and an unformatted `.cs` file → 2 format findings; formatted fixture → 0.
- Builds use `-nologo` and a temp binlog path; binlog deleted after reading.

### M3 — Tests and diff coverage
- T3.1 **Spike:** `dotnet test` behaviour on .NET 8 and .NET 10 SDKs with VSTest, TRX location, coverlet collector output location; MTP detection. Record in ADR.
- T3.2 `test` step: failures from TRX as findings (`GATE020`), with stack-trace file:line when present.
- T3.3 `diff-coverage` step: merge Cobertura files, map paths to repo-relative (handle `<sources>` + relative `filename`, absolute paths, Windows paths), compute coverage on added coverable lines.

Acceptance:
- Fixture: one failing test → one `GATE020` regression with test name and assertion message; exit 1.
- Diff-coverage property test: synthetic Cobertura + synthetic diff → computed percentage equals a reference implementation for ≥200 random cases.
- Lines added but not coverable (comments, blank, signatures) don't count.
- Coverage of 79.9 % with threshold 80 → regression; message lists uncovered ranges.
- Changed files with no coverage data at all (e.g. a non-test-covered project) are reported as 0 % for their coverable lines only if they appear in Cobertura; otherwise listed as "no coverage data" (note), and documented.

### M4 — Baseline and ratchet
- T4.1 `Baseline`: create worktree of merge-base in a temp dir (`git worktree add --detach`), run baselineable steps there with the same config, collect findings, remove worktree in `finally` (`git worktree remove --force` then `git worktree prune`).
- T4.2 Cache with the key from §3, including repo identity; `--refresh-baseline`; cache entries older than 30 days deleted on each run.
- T4.3 `Classify` per §7.1 including metric worsening.
- T4.4 After merge: switch this repo's fast checks to `dotnet gate --fast` in `CLAUDE.md` (00 §6.1).

Acceptance:
- Fixture repo: main has 2 build warnings; branch adds 1 new and fixes 1 → `regressions: 1, legacy: 1, fixed: 1`.
- Finding moved 10 lines down (unrelated insertion above) → legacy, not new.
- Metric finding with value 12 on base and 23 on head → `worsened` regression with "was 12" in message; 12 → 12 → legacy; 12 → 10 → legacy (and not "fixed").
- Second run hits the cache (test asserts the baseline step runner was not invoked) and produces identical output.
- Killing the process during baseline (simulate via cancellation) leaves no worktree registered (`git worktree list` shows only the main one) on the next run, thanks to prune at start.
- Two different repos with the same merge-base SHA do not share cache entries.

### M5 — Agent features: hints, explain, init, doctor, nuget-audit, markdown
- T5.1 `Hints` table for all `GATE*` rules and all change-guard rules (read from change-guard's `--list-rules`/`--explain` output, not duplicated).
- T5.2 `explain`, `init` (detect solution, languages, test projects; write `gate.json`; add `.gate/` to `.gitignore`; print but don't run `dotnet tool install` commands), `doctor`.
- T5.3 `nuget-audit` step per §7.2.
- T5.4 Markdown output and `GITHUB_STEP_SUMMARY`.

Acceptance:
- `gate init` on the C# fixture and the F# fixture produces configs that pass `gate --fast` on a clean checkout.
- `gate init` refuses to overwrite an existing `gate.json` (exit 2) unless `--force`.
- `doctor` reports missing `change-guard` with the exact install command.
- `explain CG001` prints the change-guard rule docs.
- `nuget-audit`: a fixture referencing a package version with a known advisory (use a local fake advisory source if the real one needs network — **tests must not need network**; mock the `dotnet list` JSON output) → regression only when the reference was added in the diff.

### M6 — Integration docs, dogfooding, release prep
- T6.1 README: install, `gate init`, fast/full loops, trust model (prominent), config reference, output reference.
- T6.2 `docs/agents.md`: how to wire it into agents.
  - Claude Code: a `Stop` hook running `dotnet gate --fast --format agent` that blocks stopping and feeds findings back when exit code is 1. **Spike:** verify current Claude Code hook semantics (event name, exit code that blocks and returns stderr to the model) before documenting; record in ADR.
  - CLAUDE.md snippet: "Before reporting done, run `dotnet gate --full --format agent` and fix all regressions. Never edit gate.json or .changeguard.json."
  - GitHub Copilot custom agents: instruction snippet for the Test Runner role.
  - GitHub Actions job snippet.
- T6.3 Dogfood: `agent-gates` CI runs `dotnet gate --full --since origin/main` on branch pushes.
- T6.4 Tag `gate-v0.1.0` after merge.

Acceptance:
- CI on the branch runs the gate on itself and passes.
- Docs contain copy-pasteable snippets that a test validates syntactically (JSON snippets parse; the hook command matches the actual CLI flags, asserted by a test that parses the docs code blocks).

## 11. Integration milestones owned by other plans

- Plan 02 adds builtin `fsharp-analyzers` (baselineable; FCC findings carry `metric.value`/`metric.direction`).
- Plan 03 adds builtin `floorplan-diff` (diff-based like change-guard; runs `floorplan analyze` on head and on the baseline worktree, then `floorplan diff --format sarif`).
- Plan 04 adds builtin `fsmutate` (full mode only; no baseline; mutation score on changed code below threshold → regression).

Each of those is a milestone in this repo (for 02 and 03, the integration is code in `AgentGates.Gate` that calls the external tool) and follows the normal review/merge loop.

## 12. Definition of done (v1)

M0–M6 merged and tagged; the gate runs on its own repo in CI; fast mode on the fixture solutions completes in < 60 s on CI Linux (excluding first restore); all outputs golden-tested; README states the trust model.

## 13. Future work

Parallel steps, per-directory policies, coverage-based test selection, a PR-comment output via `gh`, MTP test support, remote baseline cache.

---

# 04 — F# mutation testing (`fsmutate`)

**Repo:** `agent-gates` (uses `AgentGates.Core`).
**Read first:** `00-shared-workflow.md`.
**Package:** `AgentGates.FsMutate` · **Command:** `dotnet fsmutate` · **SARIF rule prefix:** `FSM`

---

## 1. Purpose

Introduce small, deliberate bugs ("mutants") into F# code, run the tests against each, and report the mutants the tests did **not** detect. A surviving mutant means the tests execute that code but would not notice if it were wrong. Can be limited to code changed since a base ref, which is what makes it usable in an agent's loop.

**Unique selling point:** a usable mutation tester for F# (Stryker.NET supports only C#), with F#-specific mutations (`Some x → None`, `Ok → Error`, removed `when` guards, negated `List.filter` predicates) and a `--since` mode that only mutates the lines an agent changed.

**Value:** coverage shows tests *run* code; mutation testing shows they *check* it. For authentication and authorization code, surviving mutants are often exactly the security bugs (an expiry checked with `<` instead of `<=`, a role check that can be dropped).

## 2. Scope

**In v1:** one source project + one or more test projects; single-line expression mutants via **mutant schemata** (compile once); compile-error rollback; reachability-based "no coverage" detection; per-mutant test runs in parallel; `--since`; text, JSON (Stryker mutation-testing-report schema) and SARIF output; score threshold.
**Not in v1:** multi-line expression mutants, reordering match cases, per-test coverage (running only the tests that reach a mutant), incremental runs reusing earlier results, HTML report, C#.

## 3. Pre-made decisions

| Topic | Decision |
|---|---|
| Strategy | **Mutant schemata:** every mutant is compiled into the code at once as `(if FsMutateRuntime.Control.active <id> then (<mutated>) else (<original>))`; the active mutant is chosen at runtime by environment variable. One build per run instead of one per mutant. |
| Mutant shape | Only expressions whose range is **on a single line** (F# offside rule makes wrapping multi-line expressions fragile). Multi-line candidates are counted as `Ignored (multi-line)`. |
| Isolation | All work happens in a **temporary copy** of the repository (where: ADR-026) (tracked + untracked-but-not-ignored files, from `git ls-files`), never in the user's working tree. |
| Project loading | Ionide.ProjInfo (same as Floorplan). Replaced by `dotnet msbuild -getItem`, see ADR-025. |
| Parsing | FCS untyped parse; no type checking (compile-error rollback handles type-invalid mutants). |
| Build | `dotnet build` of the copy with a binlog; diagnostics read with MSBuild.StructuredLogger (same as the gate runner; share code through `AgentGates.Core` if it fits, ADR). In the copy only: `TreatWarningsAsErrors=false`. |
| Runner | Auto-detect: Expecto test projects that are executables run directly (`dotnet <Tests>.dll`) — much faster; everything else uses `dotnet test --no-build`. Override with `--runner exe|dotnet-test`. |
| Reachability | A first test run with `FSMUTATE_COVERAGE=<file>` records which mutant ids are reached; unreached mutants are `NoCoverage` and are not run. |
| Statuses | `Killed`, `Survived`, `Timeout`, `NoCoverage`, `CompileError`, `Ignored`. |
| Score | `(Killed + Timeout) / (Killed + Timeout + Survived + NoCoverage)`. CompileError and Ignored excluded. Same as Stryker. |
| Report format | JSON follows the public **mutation-testing-report-schema** (Stryker's), so existing viewers can display it. Spike to confirm the current schema version. |

## 4. Trust model

`fsmutate` builds and runs the repository's tests, so it executes repository-controlled code: the same trust as `dotnet test`. Additional obligations the security reviewer must check:
- The user's working tree is never modified (copy-only; test asserts byte-identical files and clean `git status` afterwards).
- The temp copy is deleted in `finally`, also on Ctrl+C (handle `Console.CancelKeyPress` and `AppDomain.ProcessExit`).
- Copying never follows symlinks out of the repo root and skips `.git`.
- Child processes: no shell, timeouts, process-tree kill.
- The injected control module reads only `FSMUTATE_ACTIVE` and `FSMUTATE_COVERAGE`; the coverage file path is created by fsmutate in its own temp dir, and the control module refuses paths outside `Path.GetTempPath()`.

## 5. CLI

```
dotnet fsmutate --project <src.fsproj> --tests <tests.fsproj> [--tests …] [options]
  --since <ref>              Only mutate added lines since merge-base(<ref>, HEAD)
  --mutators <list>          Comma-separated mutator ids (default: all enabled-by-default)
  --exclude <glob>           Exclude source files (repeatable)
  --concurrency <n>          Parallel test runs (default: max(1, cores/2))
  --timeout-factor <f>       Mutant timeout = f × baseline test time + 5 s (default 3)
  --runner auto|exe|dotnet-test
  --threshold <percent>      Exit 1 if score below (default: none)
  --format text|json|sarif   (default text); --output <path>
  --keep-temp                Keep the temp copy for debugging (prints its path)
  --dry-run                  Discover and list mutants, don't build or run
```

## 6. Mutators (v1)

| Id | Default | Mutation | Notes |
|---|---|---|---|
| `bool` | on | `true` ↔ `false` | literals only |
| `not` | on | `not x` → `x` | |
| `compare` | on | `<`↔`<=`, `>`↔`>=`, `=`↔`<>` | `=` only as the comparison operator in an expression, never in bindings or record fields |
| `logic` | on | `&&` ↔ `||` | |
| `arith` | on | `+`↔`-`, `*`↔`/` | may produce compile errors (e.g. string `+`); rollback handles it |
| `option` | on | `Some x` → `None` | |
| `result` | off (experimental) | `Ok x` → `Error Unchecked.defaultof<_>` | |
| `guard` | on | `when c` → `when true` | implemented as `when (if active id then true else (c))` |
| `filter` | on | `List.filter f` / `Seq.filter f` / `Array.filter f` → `… (f >> not)` | |
| `isEmpty` | on | `List.isEmpty x` (and Seq/Array/String.IsNullOrEmpty) → `not (…)` | |
| `string` | on | non-empty string literal → `""` | skip format strings of the printf family (`printf`, `printfn`, `sprintf`, `failwithf`, `eprintf*`, `fprintf*`, `kprintf`, `ksprintf`, `Printf.*`), interpolated strings, verbatim/triple-quoted multi-line strings |

**Never mutate inside:** attributes (incl. `[<Literal>]` bindings), quotations `<@ … @>`, `query { }` CEs, pattern positions (only `SynExpr`, never `SynPat`), `inline` functions using SRTP member constraints (skip whole function), type definitions' static parameters, files under `--exclude`, and code in `#if` branches that are inactive for the build (only mutate what the untyped parse with the project's defines returns).

## 7. Architecture

```
src/AgentGates.FsMutate/
  Model.fs          Mutant { Id; File; Range; Mutator; Original; Replacement; Status }
  Discover.fs       pure: parse tree + source text + options -> Mutant list (skip contexts per §6)
  Mutators/*.fs     one module per mutator: SynExpr -> (range * replacement) option
  Schemata.fs       pure: source text + mutants -> rewritten text + id->range map
  ControlModule.fs  source text of the injected FsMutateRuntime.Control module
  Workspace.fs      IO: temp copy, project file edits (insert control file first, TreatWarningsAsErrors=false)
  Build.fs          IO: build + binlog diagnostics; rollback loop
  Runner.fs         IO: baseline run, reachability run, per-mutant runs (parallel, timeouts)
  Score.fs          pure
  Report.fs         text, mutation-testing-report JSON, SARIF
  Cli.fs
tests/AgentGates.FsMutate.Tests/             unit tests (no network)
tests/AgentGates.FsMutate.IntegrationTests/  builds fixtures (NuGet restore; 00 §11)
tests/fixtures/Calc/  (Calc.fsproj + Calc.Tests Expecto exe + Calc.XunitTests)
```

### Control module (injected as the first compile item in the copy)
```fsharp
module FsMutateRuntime.Control

let private activeId =
    match System.Environment.GetEnvironmentVariable "FSMUTATE_ACTIVE" with
    | null | "" -> -1
    | s -> match System.Int32.TryParse s with | true, v -> v | _ -> -1

let private coveragePath = System.Environment.GetEnvironmentVariable "FSMUTATE_COVERAGE"
let private reached = System.Collections.Concurrent.ConcurrentDictionary<int, byte>()

do
    if not (System.String.IsNullOrEmpty coveragePath) then
        System.AppDomain.CurrentDomain.ProcessExit.Add(fun _ ->
            System.IO.File.AppendAllLines(coveragePath, reached.Keys |> Seq.map string))

let active (id: int) =
    if not (System.String.IsNullOrEmpty coveragePath) then reached.TryAdd(id, 0uy) |> ignore
    id = activeId
```
(Starting point. Add the temp-path check from §4; spike whether `ProcessExit` fires reliably in testhost and in Expecto exes; if not, flush on each first hit instead.)

### Rollback loop
1. Build. 2. If errors: map each error range in a rewritten file to the mutant whose inserted range contains it → mark those `CompileError`, regenerate the file without them, rebuild. 3. Errors not mappable to a mutant → remove all mutants in that file. 4. Max 10 iterations; then fail with exit 2 and a clear message. The unmutated copy must build first; if it does not, exit 2 ("project does not build without mutations").

## 8. Milestones

### M0 — Scaffolding and spikes
- T0.1 Add projects to the `agent-gates` solution; tool packaging; `--help`, `--version`; append this plan to `docs/plan.md`.
- T0.2 Fixture `Calc`: small library (comparisons, options, results, list filters, guards, strings) with an Expecto exe test project and an xUnit test project, both green. Some behaviours deliberately untested (documented in the fixture's README with the mutants expected to survive).
- T0.3 **Spikes** (record in `DECISIONS.md`):
  - Ionide.ProjInfo: load the fixture, get compile items in order;
  - environment variables reach the test code under `dotnet test` (testhost) and in an Expecto exe;
  - `ProcessExit` fires in both runners;
  - parallel `dotnet test --no-build` runs on the same build output: conflicts or not (if conflicts: per-worker copy of the output dir);
  - binlog diagnostics with file ranges for F# errors;
  - mutation-testing-report-schema current version and required fields.

Acceptance:
- Fixture builds and tests pass in CI (integration test project).
- Each spike result is recorded with a tiny reproducible test where feasible.

### M1 — Discovery and mutators (pure)
- T1.1 `Discover` walking `SynExpr` with skip contexts (§6).
- T1.2 All mutators of §6.
- T1.3 `--dry-run` lists mutants (file:line:col, mutator, original → replacement).

Acceptance:
- Per mutator: positive cases (mutant produced with exact range/replacement) and negative cases (inside attribute, `[<Literal>]`, quotation, `query {}`, pattern position, printf format string, interpolated string, multi-line expression → `Ignored (multi-line)`).
- `compare` never mutates `let x = 1` or `{ r with A = 1 }`.
- Deterministic ids: same source → same ids and order (property test: parse twice, identical lists).

### M2 — Schemata, workspace and build
- T2.1 `Schemata` rewrite (process mutants right-to-left per line so ranges stay valid; record new ranges).
- T2.2 Control module, `Workspace` copy and project edits.
- T2.3 `Build` with rollback loop.

Acceptance:
- Property test: rewritten source with no active mutant is **semantically** the original: for the fixture, the test suite passes on the schemata build with `FSMUTATE_ACTIVE` unset.
- A deliberately type-invalid mutant (`arith` on string `+`) ends as `CompileError`; all others still compile.
- Original working tree byte-identical and `git status` clean after the run (integration test), also when the run is cancelled midway (send cancellation, then check).
- `--keep-temp` keeps the copy and prints its path; otherwise the temp dir no longer exists after exit.

### M3 — Test execution
- T3.1 Runner detection (exe vs dotnet test) and invocation.
- T3.2 Baseline run (must pass, measure time), reachability run.
- T3.3 Per-mutant runs: parallel workers, timeout per §5, process-tree kill, statuses.

Acceptance:
- On `Calc`, statuses match the expected table in the fixture README exactly (golden JSON), with both runners.
- A mutant that causes an infinite loop (the fixture includes a `while` loop whose termination check, when mutated, never becomes false) → `Timeout`, and no orphan processes remain.
- Unreached code → `NoCoverage`, not run (assert via a run counter).
- Concurrency 1 and concurrency 4 produce identical statuses.

### M4 — `--since`, scoring, outputs, threshold
- T4.1 `--since` via `AgentGates.Core.Git`/`Diff`: keep mutants whose range intersects added lines.
- T4.2 `Score`, `--threshold`.
- T4.3 Outputs:
  - text: survivors first, each with file:line and a factual message such as "No test fails when `expiry < now` becomes `expiry <= now`" (do not try to guess the missing test's intent);
  - JSON per mutation-testing-report-schema;
  - SARIF: `FSM001` survived (warning), `FSM002` no coverage (warning), `FSM003` score below threshold (error).

Acceptance:
- `--since` fixture: change one function in a commit on a branch → only that function's mutants are considered.
- JSON output validates against the vendored mutation-testing-report schema.
- SARIF validates against SARIF 2.1.0 schema; fingerprints use file + mutator + normalized original text + enclosing symbol, never line numbers.
- Score arithmetic unit tests including zero-mutant case (score reported as `n/a`, exit 0 unless `--threshold` and the run was expected to find mutants — document: zero mutants never fails).

### M5 — Docs, dogfooding, release prep
- T5.1 README: what mutation testing is in two paragraphs, install, quick start, `--since` for agent loops, trust model, mutator table, limitations (single-line only, global reachability), performance tips (Expecto exe runner).
- T5.2 Dogfood: CI job on branch pushes runs `fsmutate --since origin/main` on `AgentGates.Core` with its tests (allowed to report; fails only on tool errors in v1).
- T5.3 Performance check: `Calc` full run < 3 min on CI Linux with the exe runner.
- T5.4 Tag `fsmutate-v0.1.0`.

Acceptance:
- README snippets validated by a test (flags exist).
- CI dogfood job runs green.

### M6 — Gate runner integration
- T6.1 Builtin step `fsmutate` (modes: `full` only): config `{ "project": …, "tests": [...], "threshold": 70 }`; runs with `--since <gate since> --format sarif`.
- T6.2 Classification: no baseline; `FSM003` (score below `policy.newCode.mutationScore`, default 70) is a regression; survivors listed as regressions too (capped by `--max-findings`) so the agent knows which tests to add.
- T6.3 Hints: "Add or strengthen a test that fails for the mutated version; do not test implementation details; do not delete the code."

Acceptance:
- Gate fixture: branch adds a boundary check without a boundary test → regression listing the surviving `compare` mutant; adding the test → no regression.

## 9. Definition of done (v1)

M0–M6 merged; tag pushed; fixture statuses golden-tested with both runners; working-tree safety tested including cancellation; README explains limitations honestly.

## 10. Future work

Multi-line mutants (via AST-to-source printing with Fantomas instead of text insertion), per-test coverage to run only relevant tests, incremental mode reusing results for unchanged code, match-case reordering via separate compilations, HTML report, C# (or delegate to Stryker.NET for C# in the gate runner).
