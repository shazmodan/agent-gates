# agent-gates

Quality gates for .NET repositories that are changed by coding agents.

| Tool | Package | Command | Status |
|---|---|---|---|
| change guard | `AgentGates.ChangeGuard` | `dotnet change-guard` | in development |
| gate runner | `AgentGates.Gate` | `dotnet gate` | planned |
| fsmutate | `AgentGates.FsMutate` | `dotnet fsmutate` | planned |

## Change guard

```
dotnet change-guard [--since <ref>] [--head <ref>] [--repo <path>] [--format text|json] [--fail-on error|warning]
```

Compares the working tree, including untracked files, with the merge-base of `--since` (default `main`) and reports constructs that the change added. It reads the repository and runs `git`; it never builds or runs repository code. Exit codes: 0 clean, 1 findings at or above `--fail-on` (default `error`), 2 tool error.

A changed file that cannot be scanned is an error (CG000), not a pass. A file with `#if` is checked for every combination of branches that can be compiled; a file with more than 256 is also an error. An F# file that does not compile because of a syntax error is a note. F# is read with the syntax of the .NET 10 SDK: if the repository builds with an older SDK, a file that only that SDK accepts gets the note and is not checked.

Occurrences are counted across the whole change, so that moved code is not reported. The other side of this: adding a suppression while deleting an identical one elsewhere in the same change is not reported.

Implemented so far, for C# and F#: see [docs/rules](docs/rules).

Shared library: `AgentGates.Core`.

See `docs/plan.md` for the plan. Licensed under MIT.
