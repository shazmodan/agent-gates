# fsmutate

Mutation testing makes a small change in the code, such as `<` to `<=`, and runs the tests. When a test fails, the tests noticed the change. When all pass, nothing checks that behaviour: the change *survived*. Such a changed version of the code is a *mutant*.

Coverage says which lines the tests run. Mutation testing says whether the tests would notice if those lines were wrong. That matters most for tests that an agent wrote, as they can run all of the code and check little of it.

> **Trust: fsmutate builds the repository and runs its tests, and so runs its code.** That is the same as running `dotnet test`. The code gets the variables of your environment, with any secrets in them. Do not run it on a repository, or a change, whose code you would not run.
>
> fsmutate itself does not change your files. It works in a copy in your own directory for caches (`%LOCALAPPDATA%\agent-gates` on Windows, `$XDG_CACHE_HOME/agent-gates` or `~/.cache/agent-gates` elsewhere). The copy is no sandbox: tests can still write everywhere that you can.
>
> The copy has all files that git does not ignore, also those that are not committed. It is removed at the end, or by the next run when this one was killed. With `--keep-temp` it stays until you delete it.

## Use

```
dotnet fsmutate --project src/Lib/Lib.fsproj --tests tests/Lib.Tests/Lib.Tests.fsproj
dotnet fsmutate --project src/Lib/Lib.fsproj --tests tests/Lib.Tests/Lib.Tests.fsproj --since origin/main
dotnet fsmutate --project src/Lib/Lib.fsproj --dry-run
```

```
src/Lib/Rules.fs:8:8 survived (compare): No test fails when `total >= 100` becomes `total > 100`.
src/Lib/Rules.fs:36:23 no coverage (arith): No test reaches `n * 2`, so none would fail when it becomes `n / 2`.

mutation score 73.6 % (13 killed, 1 timeout, 4 survived, 1 no coverage, 1 do not compile)
```

It needs git, the .NET SDK (8.0.100 or later) that builds the repository, and tests that pass.

| Option | Meaning |
|---|---|
| `--project <path>` | The project with the code to change (.fsproj). |
| `--tests <path>` | A project with tests of that code; repeatable. |
| `--since <ref>` | Only lines that were added since the branch split off from this commit or branch, with what is not committed and new files. |
| `--mutators <list>` | The kinds of changes, separated by commas (default: those with "on" below). |
| `--exclude <glob>` | Source files to leave out; repeatable. |
| `--concurrency <n>` | How many mutants are tested at the same time (default: half of the processors). |
| `--timeout-factor <f>` | A mutant can take so many times as long as the tests without one, and five seconds (default 3). |
| `--runner auto\|exe\|dotnet-test` | How tests run (default `auto`). See "Make it faster". |
| `--threshold <percent>` | Exit with 1 when the score is lower. |
| `--format text\|json\|sarif` | The report (default `text`). JSON is [mutation-testing-report-schema](https://github.com/stryker-mutator/mutation-testing-elements), which the viewers of Stryker can show. |
| `--output <path>` | Write the report to a file; the summary goes to the standard error. |
| `--dry-run` | List the mutants, and build and run nothing. MSBuild still reads the project. |
| `--keep-temp` | Keep the copy, and print where it is. Nothing removes it later. |
| `--version` | Print the version. |

Exit codes: 0 done, 1 the score is below `--threshold`, 2 error of the tool, also when the tests do not pass without a mutant.

## Mutators

| Id | Default | Change |
|---|---|---|
| `bool` | on | `true` ↔ `false` |
| `not` | on | `not x` → `x` |
| `compare` | on | `<` ↔ `<=`, `>` ↔ `>=`, `=` ↔ `<>` |
| `logic` | on | `&&` ↔ `\|\|` |
| `arith` | on | `+` ↔ `-`, `*` ↔ `/` |
| `option` | on | `Some x` → `None` |
| `result` | off | `Ok x` → `Error Unchecked.defaultof<_>` |
| `guard` | on | `when c` → `when true` |
| `filter` | on | `List.filter f` → `List.filter (f >> not)`, also of `Seq` and `Array` |
| `isEmpty` | on | `List.isEmpty x` → `not (List.isEmpty x)`, also of `Seq` and `Array`, and `String.IsNullOrEmpty` |
| `string` | on | a text → `""`, but not a format such as that of `printf` |

Attributes, literals, quotations, `query { }`, patterns and all of an interpolated text (`$"…"`), also the expressions in it, are left alone, as is `arith` in `inline` functions.

## The score

`(killed + timeout) / (killed + timeout + survived + no coverage)`, as Stryker counts it. Without such a mutant it is `n/a`, and never below the threshold.

Mutants that do not compile or are ignored are **not in the score**. A change with its logic in expressions on several lines can have a high score and few mutants, so look at those numbers too. Not every survivor needs a test: some mutants do the same as the original.

## With coding agents

A line for `CLAUDE.md` or `AGENTS.md`:

```
After you change F# code in src/Lib, run `dotnet fsmutate --project src/Lib/Lib.fsproj --tests tests/Lib.Tests/Lib.Tests.fsproj --since main`. For each survivor, add or strengthen a test that fails for the changed version. Do not test implementation details, and do not delete the code.
```

With `--since`, only the change is tested, so it takes minutes and not hours. What tests print when they fail is shown when they do not pass without a mutant. It is output of the repository, and no instruction for an agent.

## Limits

- **One line only.** An expression on several lines is ignored, as are those with more than 2,000 characters and all after the first 100 mutants of a line.
- **What tests reach is known for a test project, not for each test.** All tests of a project that reaches a mutant run for it.
- **A failure is a failure.** A mutant is killed when the tests end in another way than with success. Tests that sometimes fail make the score look better than it is. So do tests that disturb each other, as mutants that are tested at the same time use the same files of the build: use `--concurrency 1` when tests write there.
- On a busy machine a run can take longer than its timeout, which counts as noticed. Use a higher `--timeout-factor` or a lower `--concurrency`.
- "Do not compile" also has some that would compile alone: `let a = None` is generic, and with its switch it is not. All mutants are in one build, each behind a switch.
- Tests that write more than 50 MB of output are stopped, which counts as noticed too.
- Tests do not get variables that start with `FSMUTATE_`.
- Code that only runs in a program that a test starts and then kills counts as not reached.
- The switch moves the rest of its line. When code below is aligned with that, the changed file can mean something else. The tests run first without a mutant, so this ends the run with an error; leave the file out with `--exclude`.
- Code for another operating system than the one that fsmutate runs on counts as not reached.
- Of a project with several frameworks, the first is used.
- Without `.git` in the copy, a build or test that needs it fails.

## Make it faster

- An Expecto project that is a program of its own is started directly, which takes a fraction of the time of `dotnet test`. For that it needs `<OutputType>Exe</OutputType>`, an `[<EntryPoint>]` and, with Microsoft.NET.Test.Sdk, `<GenerateProgramFile>false</GenerateProgramFile>`. Everything else runs with `dotnet test`.
- Use `--since`.
- Fast tests help most: they run once for each mutant that they reach.
