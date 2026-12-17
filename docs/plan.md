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
