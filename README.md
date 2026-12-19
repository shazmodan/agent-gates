# agent-gates

Quality gates for .NET repositories that are changed by coding agents.

| Tool | Package | Command | Status |
|---|---|---|---|
| change guard | `AgentGates.ChangeGuard` | `dotnet change-guard` | in development |
| gate runner | `AgentGates.Gate` | `dotnet gate` | planned |
| fsmutate | `AgentGates.FsMutate` | `dotnet fsmutate` | planned |

## Change guard

```
dotnet change-guard [--since <ref>] [--head <ref>] [--repo <path>] [--format text|json] [--fail-on error|warning] [--scope <glob>]... [--accept-config-change]
```

Compares the working tree, including untracked files, with the merge-base of `--since` (default `main`) and reports constructs that the change added. It reads the repository and runs `git`; it never builds or runs repository code. Exit codes: 0 clean, 1 findings at or above `--fail-on` (default `error`), 2 tool error.

A changed file that cannot be scanned is an error (CG000), not a pass. A file with `#if` is checked for every combination of branches that can be compiled; a file with more than 256 is also an error. An F# file that does not compile because of a syntax error is a note. F# is read with the syntax of the .NET 10 SDK: if the repository builds with an older SDK, a file that only that SDK accepts gets the note and is not checked.

Occurrences are counted across the whole change, so that moved code is not reported. The other side of this: adding a suppression while deleting an identical one elsewhere in the same change is not reported.

Tests are compared by name between the two versions: removed, skipped and focused tests, deleted test files, and tests that lose assertions are reported (CG030–CG036). Only files in test projects count: `tests/**`, `**/*.Tests/**`, `**/*.Test/**`, and the directory of every project whose name ends in the word `Tests` or `Test`. A changed file with tests elsewhere gets a note (CG000), or a warning when tests were removed or weakened there; the configuration file will make the globs and the assertion patterns configurable.

- A renamed test looks like a removed and an added one, so it is reported.
- A test with a computed name is matched by its literal parts.
- The rules read source text. They count assertions but do not know what these check, and do not see that a test is no longer run because of the test runner or code around it. Each rule lists its limits.
- Project files and solutions are read to find out which test files are compiled and run, also unchanged ones (CG034). MSBuild is never run, so conditions and computed names are not worked out: elements count whatever their condition is, and what cannot be told gives a warning.
- In the working tree, git sees a moved file as a rename only after `git add`; until then the old one counts as deleted (CG034).

Project files (`*.*proj`, `.props`, `.targets`), solutions and analyzer configuration are compared by what they say: weaker build settings and analyzer severities (CG003–CG005), new and downgraded packages and new project references (CG040–CG042). A change of `.changeguard.json` (CG090), `gate.json` (CG091) or a workflow (CG092) is always reported; `--accept-config-change` is for a person who has looked at the first one.

The change as a whole is checked too: `--scope` says where it is expected (CG050), more than 25 files or 800 lines are reported (CG051), and so are new `TODO` comments (CG060) and commented-out code (CG061).

Implemented so far: see [docs/rules](docs/rules).

Shared library: `AgentGates.Core`.

See `docs/plan.md` for the plan. Licensed under MIT.
