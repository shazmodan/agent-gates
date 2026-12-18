# Decisions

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
