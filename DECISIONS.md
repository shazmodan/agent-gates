# Decisions

## ADR-010 — Scanning F# with FCS (2026-12-19)
Context: spike T3.1 on FSharp.Compiler.Service 43.13.405. `FSharpChecker.ParseFile` parses `.fs`, `.fsi` and `.fsx` from text with `FSharpParsingOptions` alone (no project, no type checking, no `#r` resolution). Measured: with `Async.RunSynchronously` it runs on a pool thread, where 20 000 nested lambdas overflow the stack; started with `Async.StartImmediateAsTask` it stays on the calling thread, and no input up to 2 MB overflowed a 256 MB stack. Deeply nested brackets, type arguments and lambdas take quadratic time (2 000 levels about 1 s, 20 000 more than 15 s).
Decision:
- Parse and walk on the same large-stack thread with the same 20 s limit as C# (shared in `Scanning.fs`). No nesting limit before parsing: the time limit is enough. The walk uses an explicit stack and matches every node type of the pinned FCS without a catch-all, so an FCS upgrade that adds syntax breaks the build instead of leaving a gap.
- `IsExe = true` accepts files without a module declaration; `LangVersionText = "preview"`. One `FSharpChecker` per process, created on first use and called without its cache (the only static state).
- Parse errors: plan M3 asks for a note, ADR-008 makes unscanned files an error. A file with a syntax error and no `#if` is a note, because the compiler rejects it as well (checked against the real compiler: SDK 10.0.4xx also treats offside code as an error and no longer has `--strict-indentation-` or old language versions). With `#if`, a failed parse is an error: an escape hatch behind `#if RELEASE` could otherwise be hidden by garbage behind `#if FOO`. `COMPILED` (`INTERACTIVE` for scripts) is always defined.
- `#if`: FCS lists every directive with its parsed condition, also in inactive code. Besides no symbols and all symbols, the file is parsed with a set of symbols for each branch that those two do not reach (`A && !B`); branches that no set reaches are ignored, as no project can compile them. More than 16 parses, 1 000 branches or 12 symbols for one branch is an error (CG000). If the directives differ between parses, a string or comment that starts in one branch hides others, and the file is an error too.
- Qualified names: a function counts when unqualified, qualified with its own module, or qualified with any module abbreviation of the file (`module O = …Operators`), without resolving what it stands for. `UnboxGeneric` and `UnboxFast`, which `unbox` compiles to, are CG021. `nullArg` is added to the plan's list for CG023.
- CG025: every match with an unguarded wildcard case is counted, but only those with a hollow body are reported (`Occurrence.CountOnly`). So the counting of §3 also answers "had no wildcard in base". A match is identified by its matched expression, `function` by its first case; a new match counts as having had no wildcard, which the added and duplicated scenarios require.
- CG023 recognizes test projects by directory name (`tests/**`, `**/*.Tests/**`, `**/*.Test/**`); the `*Tests.fsproj` glob and configuration follow in M4 and M6.
- Snippets are source text without comments, with white space only between words.
- `SatelliteResourceLanguages=en`: FCS and Roslyn would otherwise add their messages in 13 languages to the package.
Review round 1, not changed:
- A syntax error stays a note when the repository may use an older SDK. The plan asks for the note, and `global.json` does not show which SDK builds (it can be absent or roll forward). Documented in the README and CG000; `--fail-on` cannot raise it, configuration in M6 can.
- CG023 can be avoided by placing a file in a test directory. The plan defines test projects by path, and the rule is a note that never fails the gate. M6 makes the globs configurable.
- `#nowarn"40"` (no space) is rejected by the compiler (FS3875), and `# nowarn "40"` has no effect; both checked with SDK 10.0.405. Tests record it.
- The timeout counter can be passed by the scans already running; this is the bound accepted in M2 (ADR-009).
Consequences: code that only an SDK before .NET 10 accepts (relaxed indentation) gets the note and is not scanned. Deviation from plan: yes (M3 acceptance, parse errors in files with `#if` are errors).

## ADR-009 — Scanning hostile C# with Roslyn (2026-12-18)
Context: Roslyn 5.13.0 (`Microsoft.CodeAnalysis.CSharp`, named by plan 01 §3) overflows the stack on deeply nested brackets: its lookahead for tuple and generic types (`ScanType`) has no recursion guard, and a stack overflow ends the process. Its lexer takes quadratic time on nested interpolated strings, and its parser exponential time on some short inputs (`a ? [a ? [` …: it doubles per level, and 200 levels never end) without reacting to its cancellation token.
Decision: before parsing, count nesting on Roslyn's own tokens (so comments and strings cannot distort it) and refuse files with more than 2 000 open brackets (the C# compiler fails with CS8078 between 1 000 and 3 000), 10 000 brackets inside one interpolated string, 10 000 interpolated strings, or 200 interpolated strings inside one; parse on a background thread with a 256 MB stack and stop waiting after 20 s (.NET cannot stop the thread; it ends with the process), and scan no more files after 3 such timeouts in a run (the rest get CG000); walk the tree once with an explicit stack and do no work per occurrence that depends on tree depth. A refused file gets CG000. If a parser thread cannot be started, the run fails with exit 2. Lines are counted at '\n' only, like git, because Roslyn also ends lines at U+2028, U+0085 and a lone '\r'.
Consequences: code the compiler accepts is far below the limits. A file with `#if` is parsed twice, with none and with all of the tested symbols defined; code that needs a mix (`A && !B`) is not seen. Deviation from plan: no.

## ADR-008 — When an occurrence is new; CG000 for unscanned files (2026-12-18)
Context: plan 01 §3 calls an occurrence new when it is on an added line and its (rule, snippet) count grew. Deleting the body of a catch block creates an empty catch without adding a line. §7 asks for a "skipped large file" note without naming a rule.
Decision:
- CG014 also reports an occurrence on an unchanged line when the base had no such occurrence at the corresponding line (and the count grew).
- All lines count as added when git gives no line numbers (untracked files, and files treated as binary, which `.gitattributes` can make any file) and when a file had no scanner under its old name (`.txt` renamed to `.cs`).
- Files that could not be scanned completely get `CG000`: an error, also when the base version could not be scanned either, and a note when only the base version was unscannable. The plan says note, but a note passes the gate, so padding a file past 2 MB or saving it as UTF-16 would hide everything in it (security review, rounds 1 and 2). A repository with a large generated file that changes often needs an `allow` entry, which comes with configuration in M6. UTF-16 files are not decoded: git gives their committed content as bytes that the runner reads as UTF-8, and the error is enough.
- CG001 has one occurrence per warning code. Snippets are token texts without trivia, and SuppressMessage snippets leave out the justification.
- If a construct is moved and another identical one is added, both are reported: they cannot be told apart. Likewise, deleting one construct cancels out adding an identical one elsewhere in the change; this follows from the counting in §3 and is stated in the README.
- Untracked nested git repositories are not part of the change.
Deviation from plan: yes (§3 "New occurrence", extended for CG014; §7 and 00 §12.3, severity of skipped files).

## ADR-007 — Link resolution follows the platform's path semantics (2026-12-18)
Context: security review rounds 2 and 3 found two ways the containment check's view of a path differed from the OS's: '..' in a link target was collapsed lexically (the OS applies it to the real directory on POSIX), and '\\' was treated as a separator on Linux/macOS (where it is a name character).
Decision: `Paths.realPath` walks segments itself: '.' skipped, '..' pops the last resolved component, link components are replaced by their target's segments, link targets are never normalized with `GetFullPath`, and only the platform's separators split segments ('/' everywhere, '\\' on Windows only). On Windows, which collapses '..' in reparse targets lexically, the resolver is stricter than the OS (fails closed). `canonicalRoot` input is trusted (from `git rev-parse --show-toplevel`). Deviation from plan: no.

## ADR-006 — M1 review round 1: resolution and rebuttals (2026-12-18)
Context: reviewer and security-reviewer raised blocking and non-blocking findings on M1.
Decision (fixed): diff output pinned (`--src-prefix=a/ --dst-prefix=b/ --no-relative --inter-hunk-context=0`, `-c diff.noprefix=false -c diff.mnemonicPrefix=false -c diff.relative=false -c color.ui=false`); SARIF URIs percent-encoded per segment; `Paths.resolveWithin` resolves every link along the path like realpath(3) (max 40 hops) and checks the real path; `Process.run` resolves bare executable names from absolute PATH entries only and sets `NoDefaultCurrentDirectoryInExePath=1`; git children get the `Minimal` environment; `Git.execIn` is internal; filter names read with `config -z`; `Paths.ofGitPath` for git-reported paths (only '/' separates; drive-letter check Windows-only in `repoPath`); `Diff.parse` returns `Result` (overflow-safe numbers, at most `MaxChangedLines` = 2 000 000 changed lines; deviation from plan §7's `-> FileChange list`); stdin bounded by the timeout; `sanitizeForTerminal` strips all Cf characters and lone surrogates, maps Zl/Zp to spaces; fingerprint fields length-prefixed (format change before any release); SHAs must be exactly 40 or 64 hex; refs with ':' rejected; `GitFailed` stderr truncated to 4 KB; `Sarif.read` caps input at 100 M characters and catches all parse exceptions.
Rebuttals / deferred (non-blocking):
- `Git.exec` stays public with arbitrary subcommands: the gate runner needs `worktree add/remove/prune` and similar; an allow-list would be speculative now. Every call still gets the full hardening (filters, hooks, fsmonitor, ext-diff, textconv). Revisit when the gate's needs are known (plan 05 M4).
- `Sarif.read` does not check path containment: it has no repository root. Callers (gate, plan 05 M1) must map every location through `Paths.toRepoPath`/`Paths.repoPath` and reject failures; documented on `read`.
- A grandchild that outlives a child which exited normally can keep the pipes open; `Process.run` then times out and kills what is still reachable, but an orphaned grandchild cannot be found from a dead parent. Fixing needs Windows job objects / POSIX process groups; recorded as a follow-up. The timeout case (child still alive) kills the whole tree and is tested.
- Global git config (under HOME) is trusted as the machine owner's; system config is skipped. Repository config is untrusted and neutralized per call.
Deviation from plan: yes, `Diff.parse` signature (plan 01 §7).

## ADR-005 — SARIF schema from SchemaStore (draft-07); FileChange carries IsBinary (2026-12-18)
Context: the OASIS copy of the SARIF 2.1.0 schema declares JSON Schema draft-04, which JsonSchema.Net (named by plan 01 M1) does not support. SchemaStore publishes the same schema as draft-07, with `additionalProperties: false` (stricter).
Decision: vendor `tests/schemas/sarif-schema-2.1.0.json` from SchemaStore and write `$schema: https://json.schemastore.org/sarif-2.1.0.json`. `Diff.FileChange` gains `IsBinary` (plan 01 §7 types are a starting point) so binary files are explicit rather than "no lines". `Location` with `StartLine = 0` means a file-level location (no SARIF region). Deviation from plan: no.

## ADR-004 — Hardened git runner details beyond 00 §12.2 (2026-12-18)
Context: 00 §12.2 lists the baseline hardening. Writing the malicious-repository test showed further routes to code execution.
Decision:
- `core.hooksPath` points at a fresh, never-created directory under the temp path (random name per call) instead of creating an empty one: no hooks can exist there and nothing needs cleaning up.
- `--no-ext-diff --no-textconv` are inserted by the runner itself after `diff`, `log`, `show`, `whatchanged`, `format-patch` (and `--no-textconv` after `blame`/`annotate`), so callers of `Git.exec` cannot forget them. The test caught `log -p` running a textconv driver before this.
- Filter drivers (`filter.<name>.clean/smudge/process`), which git runs on working-tree files during `diff`/`status`/`add`, are discovered once per `Git.openRepo` (`git config --get-regexp ^filter\.`, which executes nothing) and overridden with empty commands on every later call. A driver name that cannot be passed safely to `-c` (contains `=` or a newline) makes `openRepo` fail with `UnsafeConfig`.
- Also set: `--literal-pathspecs` (no pathspec magic from user paths), `log.showSignature=false` (no `gpg.program`), `diff.ignoreSubmodules=all`, `GIT_NO_LAZY_FETCH=1`; inherited `GIT_*` variables are removed from the child environment before ours are set.
- File contents are read with `git cat-file blob <sha>:<path>` (never filtered) rather than `git show`.
- Ref validation rejects empty, > 255 chars, leading `-`, any `..`, whitespace and control characters; refs are resolved to SHAs with `rev-parse --verify --end-of-options`, and every later command takes SHAs only.
Consequences: one extra `git config` call per repository. Deviation from plan: no (stricter than 00 §12.2).

## ADR-003 — Expecto 10.2.3 instead of Expecto 11 (2026-12-17)
Context: the only VSTest adapter for Expecto, YoloDev.Expecto.TestSdk, supports Expecto `>= 10.2.3` (0.16.1); its 1.0.0 release requires Expecto `< 10`. Expecto 11.1.1 therefore cannot run under `dotnet test`.
Decision: pin Expecto 10.2.3 and YoloDev.Expecto.TestSdk 0.16.1. Consequences: revisit when the adapter supports Expecto 11. Deviation from plan: no (the plan names no version).

## ADR-002 — FSharp.Core and FCS pinned to the versions in SDK 10.0.4xx (2026-12-17)
Context: SDK 10.0.405 ships the F# compiler as FCS 43.13.405 with FSharp.Core 10.1.405. The newest packages on NuGet (FCS 43.14.102, FSharp.Core 11.0.102) belong to the next compiler.
Decision: `global.json` asks for 10.0.400 (latestFeature); FSharp.Core is pinned to 10.1.405 and referenced explicitly (implicit reference disabled); FCS will be pinned to 43.13.405 (which requires exactly that FSharp.Core). CI installs `10.0.4xx`. Consequences: compiler and FSharp.Core never drift apart; upgrading is one coordinated change. Deviation from plan: no.

## ADR-001 — Branch names `feature/m<N>-<name>` (2026-12-17)
Context: 00 §4 names milestone branches `m<N>-<short-name>`; the human's standing instructions require `feature/<summary>` (or `fix/<summary>`) with at most five lowercase, hyphen-separated words.
Decision: use `feature/m<N>-<short-name>`, e.g. `feature/m0-scaffolding`; review fix branches are not used (fixes land on the milestone branch). Consequences: branch names satisfy both rules. Deviation from plan: yes (00 §4 step 2).
