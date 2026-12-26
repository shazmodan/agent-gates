# Decisions

## ADR-044 — F# files that no analyzer saw are findings (2026-12-25)
Context: the step `fsharp-analyzers` took it that the analyzers see what the build compiles (security review of ADR-042). Tried with fsharp-analyzers 0.43.1: a `Compile` item with a condition on `DesignTimeBuild`, or on `UseSharedCompilation`, which only the build of the gate sets, is in the assembly, and nothing looks at it. The same is true for files that another `Directory.Build.props` adds when a project is built a second time through a link to its directory.
Decision:
- The step asks FSharp.CognitiveComplexity.Analyzers, with the variable `FCC_REPORT_FILES`, to name each file that it gets (`FCC100`, from version 0.2.0), and compares them with the `.fs` files that git tracks or does not ignore. One that is missing is a finding, GATE051. The base is compared in the same way, so old ones do not fail the gate.
- Rejected: asking MSBuild for the files, for the reason in ADR-042. Rejected: giving the tool the properties of the build, because a condition can use any other one.
- A file counts unless the nearest directory above it with projects has only projects that `exclude` leaves out. One next to a project that the solution does not name counts too: that project can be an old finding, which does not fail the gate.
- The finding is another one when the content of the file changes, without its line endings, which can differ in the checkout of the base. Otherwise new code could go into an old file that no project had.
- The content of a link that leads out of the repository is not read. The finding is another one when the link itself changes.
- A glob in `exclude` that matches the file itself also leaves it out of GATE051, for shared files of tests. It does not leave out findings in a file that the analyzers see.
- Files are compared without links, because a project can be reached through one. A project that the solution names through a link is another project than the one that git lists: each can be built with other shared files, so the second one is GATE050 when the solution does not name it too.
- The names come from the SARIF file, whose JSON keeps every name apart. A path counts only when it is a full one without `..`: after a link that leads elsewhere for the system than for .NET.
- Rejected: the text output of the tool, which names the files with `--verbosity d`. That was built first. A name with a line break, a `ProjectReference` with one that MSBuild repeats in a warning, and on Windows the conversion to the code page of the console (U+25D9 is written as a line break, U+2215 as `/`) all make a line that names another file. Each was seen with fsharp-analyzers 0.43.1.
- The step fails when no analyzer names a file, or in words that it does not know. Otherwise the check would be gone without a word with an older version of the package or with other analyzers only. A setting to go without it is not there: nobody needs it yet.
- `gate init --fsharp-analyzers` installs version 0.2.0 of the package. It has the same owner as this repository.
- Accepted: a file with another extension (`.fsx`, `.ml`), a file that git ignores, a file below a project in `exclude` that a product compiles (as in ADR-041), also when the change itself adds that project and a glob such as `**/*.Tests.fsproj` matches it, an old file without a change that a project starts to compile under such a condition, files in submodules, and code between `#if` that is only there for the build. A person sees the first ones in the diff. Build code that changes the result itself runs with the rights of the build anyway.
Consequences: a repository with the step needs version 0.2.0 of the package when it updates the gate, also in `analyzers` of its `gate.json`. A new F# file that is in no project fails the gate, also when somebody only forgot to add it. A gate that used to pass can fail.
Deviation from plan: no.

## ADR-043 — Lock files for packages (2026-12-24)
Context: `Directory.Packages.props` pins the direct packages only. The versions of the indirect ones, which the tools bring with them, were neither recorded nor checked (security review of M0, deferred twice).
Decision:
- Every project has a `packages.lock.json` with the version and the hash of each package. The fixtures have none: they have their own `Directory.Build.props`, and tests copy them.
- With `CI=true`, which GitHub sets for `ci.yml` and `publish.yml`, a restore fails when the lock files do not fit (NU1004) or a package has another hash (NU1403). Elsewhere a restore updates them when the packages of a project change; another hash is an error there too.
- NuGet writes a lock file that is missing, also in locked mode. Both workflows therefore fail when the restore changed or made a file.
- FSharp.Core comes from nuget.org like the other packages, and not from the copy that the SDK brings.
Consequences: after a change in `Directory.Packages.props`, run `dotnet restore` and commit the lock files too. The tools in `dotnet-tools.json` have no lock file; their versions are pinned, but not their hashes. When NU1403 is about an old copy on a computer, `dotnet nuget locals global-packages --clear` removes it.
Not covered: the reference and host packs that the SDK downloads for net8.0, whose versions follow the SDK, and the packages of the fixtures, which the tests restore, also in `publish.yml` before it packs.
Deviation from plan: no.

## ADR-042 — F# projects that nothing looks at are findings (2026-12-24)
Context: the step `fsharp-analyzers` only knows the names that `dotnet sln list` prints (security review of ADR-041). A change could take a project out of the solution and keep a `ProjectReference` to it. It was still built, but nothing looked at it. On Windows the same was true for `src/A.fsproj.` in a `.sln`: `dotnet build` builds `A.fsproj` then, and the step dropped the name.
Decision:
- The step compares the F# projects that git tracks or does not ignore with those that it looks at. One that is in neither the solution nor `exclude` is a finding, GATE050. The base is compared in the same way, so old ones do not fail the gate.
- Rejected: asking MSBuild for the projects that are built (the restore graph of NuGet). A condition in a project can tell that question from the build, by a property, a configuration or a target, and the same file has many spellings. The list of git does not depend on what a project says.
- The step does not analyze such a project by itself: nothing says that it compiles, and one that does not compile fails the step.
- The finding does not follow a file that git takes for a renamed one. Otherwise code could take the place of an old project that nothing looked at. A project outside of the solution that gets a new name is reported again.
- Accepted: a project that was not looked at on the base stays an old finding when a change starts to refer to it, F# code in a project with another extension, and projects in submodules or in files that git ignores. The same goes for new code in the files of such an old project: the finding is about the project, whatever is in it.
- Accepted: without a result of the base, only projects whose own file changed are reported. That is so with `--no-baseline`, and when the step fails or is skipped on the base, which the report says.
- Accepted: a target of the repository that deletes the project file after the build. The list is made after the build, and a file that is gone is left out, so that a person can delete a project without `git add`. This takes a change of build code, which runs with the rights of the build anyway.
Consequences: a new F# project has to be in the solution or in `exclude`.
Deviation from plan: no.

## ADR-041 — Only `gate.json` leaves projects out of `fsharp-analyzers` (2026-12-23)
Context: the step left out projects that refer to `Microsoft.NET.Test.Sdk` or set `IsTestProject` (ADR-023). A change could do that to any project, and none of its code was looked at. `csharp-complexity` never had this (ADR-036).
Decision:
- `exclude` of the step has globs of project files. They are for projects and not for source files, because the tool runs on projects.
- `includeTests` is removed. Its default cannot stay, and `true` is what happens without `exclude`. The error for it names `exclude`, so that nobody has to guess.
- `gate init` writes the paths of the projects with tests, not their directories: another project in the same directory is still looked at, so it needs no message for that as `csharp-complexity` does.
- Accepted: a file that moves to a project in `exclude`, or a new project that a glob there matches, is not looked at. A person sees that in the diff, and with the paths that `gate init` writes a new project only matches when its path differs in nothing but case, which Linux allows: globs ignore case everywhere, so that every computer gives the same result.
- `gate init` does not write a path with `*`, because it would match other projects, and it names the projects that it leaves out: a project can say that it has tests when it has none.
- Names come from `dotnet sln list`, one on each line. The step fails when a name has a space at its start or end, and when a `.slnx` has a control character in a path or a document type, and a project that is not there is never left out. Otherwise the name of one project could be read as that of another in `exclude`.
Consequences: a `gate.json` with `includeTests` stops with an error, and one without `exclude` gets findings in tests. Old ones are compared with the base as always. The next release of the gate is therefore 0.3.0.
Deviation from plan: no.

## ADR-040 — Sightlines 0.1.1 (2026-12-23)
Context: Sightlines 0.1.1 ends with exit code 1 when its build fails, and `analyze` also reads the `sightlines.json` of the current directory for a solution below it (ADR-008 of that repository). Both were follow-ups of this one.
Decision:
- The test with the real tool uses 0.1.1.
- The step still looks for "The build failed" in the output, and does that before it looks at the exit code or for a missing tool, because the output of the build can say anything. A repository can have 0.1.0 in its manifest, which ends with 0 on the output of an earlier build. With both versions the reason is the same.
- The step runs `analyze` at the top of the repository, so the file there now counts for `exclude` and `catalogs` too, as it did for the rules of `diff`. Nothing changes in the gate for that; it guards the file already (GATE003).
- The test also runs in the build job of `publish.yml` (ADR-039). That was looked at again for 0.1.1 and is accepted for this version too: it has the same owner, was built by the `publish.yml` of its repository from a reviewed commit, and cannot be replaced on nuget.org.
Consequences: a repository with such a file at its top can get another model when it updates the tool.
Deviation from plan: no.

## ADR-039 — Sightlines comes from nuget.org (2026-12-23)
Context: the owner published Sightlines 0.1.0 on nuget.org, which was the condition of ADR-038 for a release of the gate with `sightlines-diff`.
Decision:
- The hints install it like the other tools, with `dotnet tool install Sightlines`. This replaces what ADR-024 and ADR-038 say about a directory as the only source.
- The follow-up that `gate doctor` warns about a missing `packageSourceMapping` is dropped: the package on nuget.org is the right one now.
- A test runs the step with the real Sightlines 0.1.0 on the fixture Mixed, with a planted effect in a pure module of each language. It takes about a minute. The other tests keep the program that stands in for the tool, because it can fail on demand.
- The test has a `nuget.config` with nuget.org only. It also runs in the build job of `publish.yml`, before the package is made, so the tool could change what is published. Accepted for this version, which cannot be replaced on nuget.org and has the same owner; the other packages that tests use have the same reach. A change of the version in the test is reviewed as a change of the release.
Consequences: that test needs nuget.org, as the fixture did already for its packages.
Deviation from plan: no.

## ADR-038 — The step `floorplan-diff` is `sightlines-diff` (2026-12-23)
Context: Floorplan is called Sightlines now, with another command, package and file with rules (ADR-007 of that repository). Versions 0.1.1 and 0.1.2 of the gate have the step under the old name.
Decision:
- The step is `sightlines-diff`. It runs `dotnet sightlines` and reads `sightlines.json`, which is guarded (GATE003). The rule ids (`FP001` and so on) stay.
- `floorplan-diff` in `gate.json` is an error that says the new name. It is not another name for the step: the tool does not read `floorplan.json` any more, so its rules would be left out without a word.
- `floorplan.json` stays guarded (GATE003), and the step fails while there is one beside the solution or at the top of the repository. A change of the gate that forgets the file would turn its rules off for every later change.
- The change that updates the gate has no model of the base, because the tool in the manifest of the base has the old name. Accepted: without a base only broken rules in changed files count, as before, but that change is always GATE003. The documentation says to do it in a change of its own.
- Anybody can register the free name `Sightlines` on nuget.org, and `dotnet tool restore` could take that package. No version of the gate with this step is released before the owner has published the package there.
- The package is not on nuget.org yet, so the hints still name a directory as the only source (ADR-024).
Consequences: a repository with the step changes `gate.json`, the tool manifest and the name of the file with the rules when it updates the gate. That is GATE003, so a person looks at it. Decisions before this one keep the old name.
Deviation from plan: yes (the plan names the step `floorplan-diff`).

## ADR-037 — Mutation testing of C# is done by Stryker.NET (2026-12-22)
Context: fsmutate is for F#. C# needed the same, with a tool of its own or an existing one.
Decision:
- Stryker.NET (tried with 5.2.0): free, open source (Apache-2.0), kept up to date, and it knows far more mutations than a new tool would. The builtin `stryker` is an adapter for it, as `fsharp-analyzers` is for that tool. fsmutate stays for F#, which Stryker does not support.
- The gate writes the configuration, and passes it by name. One of the repository could leave code out, and a change of it is not GATE003.
- Its option `--since` is not used, because the gate knows the added lines already, also of files that are not committed. Stryker gets the changed files as patterns, and the gate keeps the mutants that touch an added line. Its patterns can name parts of a file, but an expression that starts before the part would be left out.
- The score is computed by the gate from the added lines. Killed and timed out mutants were noticed. Those that do not compile, or whose block is tested instead, do not count. A status that is not known fails the step.
- Every other mutant that Stryker ignored is code that the change hides, by a comment or an attribute, and counts as not noticed (STK004). A reason that a later version adds is therefore counted too. The text of a comment is a reason as well, so the one of Stryker for blocks is only believed when the file does not have that text.
- The line numbers of Stryker are those of the compiler. `#line`, a lone carriage return, U+0085, U+2028 and U+2029 make them other ones than those of git, which would move code out of the change. Everything in such a file counts. The search for `#line` also finds it where it is none, which only makes the step stricter.
- A changed file that git takes for binary (`*.cs -diff`, a NUL, UTF-16) has no lines, and is now new as a whole for every step.
- Stryker runs in the directory of the project, where a tool manifest or `global.json` wins over the one that GATE003 guards. The step fails when there is one, also one that git ignores or that is behind a link.
- Notes about code that nobody looked at have the property `gate.leftOut`, and the reports name them. They do not fail the gate: generated files, such as migrations of a database, are common.
- Accepted: files that say that a tool wrote them are not in the report, which the report names. A file in another directory is named only when it says so, because most of those are not in the project. A change of only tests runs nothing, unless a file that builds a project changed too. Code that Stryker cannot compile a mutant for has none that count.
- The tests use a stand-in with reports in the form of the real ones. The real tool was run by hand on 2026-12-22 (55 s for a small change), because it needs a restore and minutes in CI.
Deviation from plan: yes (new step).

## ADR-036 — The gate measures the complexity of C# itself (2026-12-22)
Context: F# has analyzers for complexity (ADR-023), C# had nothing. The plan was SonarAnalyzer.CSharp.
Decision:
- Not SonarAnalyzer: its license (Sonar Source-Available License 1.0) excludes using artificial intelligence to work with what it gives, and coding agents read the results of this gate.
- The builtin `csharp-complexity` reads the syntax with Roslyn, which change-guard uses already. No build, no tool and no package in the repository, about 3 ms for a file, so it also runs in the mode `fast`.
- The score follows the paper "Cognitive Complexity" (G. Ann Campbell); its worked examples are the tests. Patterns with `and` and `or` count as conditions do. Only a direct call of a method by itself counts as recursion, seen by its name and number of arguments, because there are no types.
- Limits are in `gate.json`, so that a change of them is GATE003, as for the rest of the file. The defaults are 15, 3, 7 and 60. In five C# code bases (about 2 700 functions) at most 2.5 % of the functions were above any of them.
- The rules are CSM001 to CSM004, apart from FCC001 to FCC004: the scores of the two languages are not the same measure.
- Only `gate.json` leaves files out (`exclude`), and `gate init` puts the directories of test projects there. The step does not look for tests itself: a change can add a project, or a property, that calls any code a test, and a change of `gate.json` is GATE003.
- Links, files that are too large, too deep or with too many symbols are warnings. Their content is in the identity, so that they are new again when they change.
- A file with `#if` is read once for each of these: no symbols, all of them, each alone, and all but one. The worst value of each function counts. Only functions above a limit are held in memory, and at most 2,000 of a file.
- Accepted: a branch that needs several symbols and the absence of several others is not seen. Files that say that a tool wrote them give notes, as the compiler leaves them out of its analyzers; a change can use that, so the notes are shown.
Deviation from plan: yes (no Sonar).

## ADR-035 — The gates are for C# and F#, also in one solution (2026-12-22)
Context: the steps were written for both languages, but only F# had a fixture, and `gate init` added `floorplan-diff` only with F# projects.
Decision:
- The fixture `tests/fixtures/Mixed` has C# and F# projects that call each other. One test plants a problem in each language and expects both from `build`, `format`, `test` and `diff-coverage`; another does it for change-guard.
- No test proves it for two steps: Floorplan has no package that CI could install (ADR-024), and `nuget-audit` needs the live list of advisories. Both were checked by hand on the fixture on 2026-12-22, with the real tools. A file effect in `CsLib` and in `FsLib.Discount`, both declared pure, gave FP013 for each, also through a call from F# to C#. `Newtonsoft.Json` 12.0.1 in `CsLib.csproj` and `FsLib.fsproj` gave GATE040 for each.
- `gate init` adds `floorplan-diff` to every solution when the tool is installed, because Floorplan reads C# too.
- `fsharp-analyzers` and `fsmutate` stay for F#. Complexity and mutation testing of C# get steps of their own.
Deviation from plan: no.

## ADR-034 — Comments that silence F# analyzers are CG001 (2026-12-22)
Context: `// fsharpanalyzer: ignore-line FCC001` silences an analyzer (ADR-023), and nothing reported it.
Decision:
- They are new suppressions like `#nowarn`: one occurrence for each command and code, so that moved ones are not new, and another command for the same code is.
- The reader does what the SDK of the analyzers does (0.43.1, module `Ignore`), also where that is unexpected: it looks at the whole line of a `//` comment, also at a string in it, tries the commands in a fixed order, and looks lines up in a text where a lone `\r` ends one, which is not so for the compiler. A stray `\r` could silence a whole file unseen otherwise. All forms were compared with the real tool.
- A region counts when it has an end. These comments are therefore also reported on a line that did not change, as CG014 is: the end, or a `\r`, can be added somewhere else. Not when the old version of the file could not be read completely.
- Accepted: a suppression that is removed in one place and added in another with the same code is not new, as for every rule. Neither is a region whose end moves down.
Deviation from plan: yes (plan 01 names only `#pragma` and `#nowarn` for CG001).

## ADR-033 — `gate init` can install the analyzers for F# (2026-12-22)
Context: the step `fsharp-analyzers` needs a tool, a package in a project and a path with the version of the package. Doing that by hand took four steps, and a wrong combination of versions finds nothing.
Decision:
- `dotnet gate init --fsharp-analyzers` does all of it. Without the option `gate init` installs nothing, as before.
- The versions of the tool and the package are constants of the gate, because analyzers only load in a tool with the same version of their SDK. Another version in the repository is refused, not changed. A new release of the analyzers therefore needs a new release of the gate.
- `dotnet add package` and `dotnet tool install` change the files, not the gate: they know central package versions and set `PrivateAssets`. The names and versions are constants.
- The package sources are those of the repository, and are printed: private feeds and mirrors have to work, and a person who runs the gate already runs code of the repository.
- `gate init` without the option now uses the version of the package that a project names, and not the newest one that is on the computer.
- The files that can change are read first, and put back when anything fails or the command is cancelled. Links are refused. The printed address of a source keeps its path, which some feeds need to be told apart. A lock file with a name of its own (`NuGetLockFilePath`) is not put back. A process that is killed can still leave the tool or the package behind.
Deviation from plan: yes (plan 05 has no option that installs).

## ADR-032 — Releases are published by a workflow that the owner approves (2026-12-22)
Context: packages were only tagged, and the shared workflow (§6.3) says that tags trigger nothing beyond CI and that publishing stays manual. The owner asked for a pipeline on 2026-12-22, as in fsharp-cognitive-complexity (ADR-014 there).
Decision:
- `.github/workflows/publish.yml` runs on the version tags of the four packages: tests on Windows and Linux, the package of the tag, the push to nuget.org, a GitHub release. The start of the tag chooses the package. Setup and use are in `docs/publishing.md`.
- Trusted Publishing instead of an API key. Only the publish job can request the token, and it runs no code of the repository. The environment `nuget` needs the approval of the owner and accepts only these tags; a tag ruleset lets only administrators create, change or delete them.
- The publish job gets the artifact by the ID that the build job reported and compares the file name, and the ID and version in the `.nuspec`, with the tag. It pushes that one file, and a version that exists already fails the run.
- Runs are kept apart for each tag, not in one group: GitHub cancels a waiting run when a newer one of its group comes, and a run waits as long as it takes to approve it.
- Agents still publish nothing: they push no version tag unless the owner asks for that release, and never approve a run.
- The first versions are 0.1.1: the commits of the 0.1.0 tags have no workflow, and a public tag is not moved.
Deviation from plan: yes (00 §6.3: a tag starts a release here; the rest of the shared file holds).

## ADR-031 — One git process reads the files of commits (2026-12-21)
Context: change-guard started `git cat-file blob` for every file of a commit, which took most of the time of a run on Windows.
Decision:
- `Git.BlobReader` keeps one `git cat-file --batch` process for a run, with the arguments and environment of every other git call. Requests take turns.
- `Git.showFile` stays the reference: whatever the process does not answer with a file (missing, a directory, an unexpected answer, a process that ended or took more than 60 s) is read with it. So results and errors are the same, and at worst a run is as slow as before. After a failure no new process is started.
- A path with a control character is read with `showFile` too. A request is one line, of which git drops a carriage return at the end, so a file name could ask for another file or make a second request. `-z` would need git 2.38.
- The size comes before the contents. For a file over the limit the process is stopped and a new one started, instead of reading a file of any size to its end.
Measured on Windows with 50 changed C# files, the same output: 6.2 s before and 2.9 s after with `--head`, 4.7 s and 3.1 s for the working tree.
Deviation from plan: no.

## ADR-030 — fsmutate as a step of the gate (2026-12-21)
Context: plan 04 M6. A score below the threshold is a regression, with the survivors listed as regressions too.
Decision:
- Survivors fail the gate only together with the score. If each one failed it, the threshold would mean nothing, and some mutants cannot be noticed by any test. With a good score they are notes, which the report counts.
- There is no baseline: the tool gets the merge-base of the gate with `--since`, so all that it finds is new. FSM003 has no line, so the step marks its findings as new (`FailOn`), as that of change-guard does.
- `modes` may only be `full`, which is the default of this builtin. `args` are refused, because `--exclude` and `--mutators` decide what is checked.
- `threshold` of the step comes before `policy.newCode.mutationScore`, as for `diff-coverage`.
- A result that does not fit the exit code (1 only with FSM003) fails the step.
- The hints are documents of the gate (`docs/gate-rules/FSM00x.md`), so that `--explain` works without the tool.
- `gate init` does not write the step: which tests belong to which project is not known.
- Accepted: a process that a test leaves behind could write another result, as in every step that runs code of the repository. A threshold of 0 is allowed, as for `diff-coverage`; setting it is GATE003.
Deviation from plan: a clarification. The plan does not say what survivors are when the score is good enough.

## ADR-029 — Score and reports (2026-12-21)
Context: plan 04 M4.
Decision:
- `--since` compares with the point where the branch split off, and includes what is not committed and new files, as the change guard does. A mutant is in when one of its lines was added. The others are left out before the build, so that only those of the change are built and run.
- Without a mutant to test there is no build, no score (`n/a`) and never a failure: a change of comments only has nothing that a test could notice.
- The score is shown with one decimal, rounded down, and compared without rounding: 69.99 % is not shown as 70 %.
- With `--output`, the summary goes to standard error, as with the change guard.
- The text and SARIF have only what no test notices. JSON has all mutants, also those that do not compile and the ignored ones with the reason.
- A fingerprint has the rule, file, names around the expression, mutator and original text. Two equal expressions in one function have the same one. The name that a member has for its object is not in it.
- FSM003 is there only with `--threshold`.
- The schema of the JSON report is a copy of `mutation-testing-report-schema.json` of stryker-mutator/mutation-testing-elements (Apache-2.0), used by a test only.
- What is ignored or does not compile is not in the score, so that code on several lines can make it look better. The summary has those numbers, and the README has to say it (M5).
- `--dry-run` lists all mutants as text, and refuses `--threshold`. With another format their status is `Pending`.
Deviation from plan: no.

## ADR-028 — Running the tests (2026-12-21)
Context: plan 04 M3.
Decision:
- **The first run, without a mutant, is on the changed code**, and it has to pass. That also shows when a switch changed the meaning of a line (ADR-026). The message says so, with the end of what the tests wrote. The run for the reachability has to pass too.
- `auto` starts a program itself only when the project has the package Expecto, makes an `Exe`, and has a program of its own (`GenerateProgramFile` is not `true`). The program that Microsoft.NET.Test.Sdk makes runs no tests, so that every mutant would survive. This is read after the build, because packages set it.
- Of a test project with several frameworks, the first is used.
- For a mutant only the projects that reach it are run, one after another up to the first that fails. The timeout is for each of them.
- Tests that write more than 50 MB count as `Timeout`: they do not end by themselves either. This replaces what ADR-025 says about a run that fsmutate stops. All other ways to stop a run are an error of the tool.
- Every other end of the tests than a success is `Killed`, also a crash: a mutant can cause one. Tests that disturb each other when they run at the same time can therefore look better than they are, as can a machine that is so busy that a run takes longer than its timeout. The README has to say so, with `--concurrency 1` and `--timeout-factor` (M5).
- A project whose tests wrote no file reaches nothing. That is no error, as the code can have no tests, but a warning: it can also be the wrong project.
- What the tests reach is written where they can write too. Links, more than 10,000 files and more than 16 MB are refused, and empty ones, as a pipe is, are not opened.
- The tests run in the directory of the file that the build made, which has to be in the copy.
- Variables that start with `FSMUTATE_` do not reach the tests from outside, so that fsmutate can run on itself.
- Whole runs are in `Analysis`, without a command line, so that tests see statuses and not text.
Consequences: a mutant that only a program reaches that is killed counts as `NoCoverage`.
Deviation from plan: no.

## ADR-027 — Mutants in the build (2026-12-21)
Context: plan 04 M2.
Decision:
- **Mutants in each other are written in each other.** `a + b` has mutants of its own and of `a`. Those of `a` are in the `else` part of the outer one, so that each is there once.
- **Of the errors of a build, those in the new text of a mutant decide.** Only that mutant can cause them, and they cause others next to it (ADR-025). When there are none, it is the innermost mutant around an error; then all on the line of one, such as for a value whose type became too general, which is an error at its name; then all of the file. The plan has no step for the line: one such value would leave out a whole file.
- A mutant with an error that is inside of another one is tried again without that one. In `name + ".exe"` the compiler also reports `".exe"` → `""`, only because of the `-` around it. After five builds this stops, so that others are left to get a build that works. Such a mutant then counts as `CompileError`.
- An error in a file without mutants cannot be of one that is known, although a mutant can have caused it. The run ends with that error, as it does after ten builds.
- The module with the switches is a `CompileBefore` item, which F# compiles before all files of the project. It has a name of its own next to the project file; a project that has such a file is refused.
- `TreatWarningsAsErrors=false` and an empty `WarningsAsErrors` are given to `dotnet build`, and are not written in the projects: so they win over what a project says itself.
- The reader of the binlog is one source file, `src/Shared/BuildLog.fs`, in both the gate and fsmutate, and not in `AgentGates.Core`: its library would come with the change guard, which builds nothing.
- `CompileError` says that a mutant cannot be written with its switch. Alone it could compile: `let a = None` is generic, and `let a = (if … then None else Some [])` is not. A mutant around the place of an error that another one caused can also be left out. Both are no result, and not a wrong one; the README has to say so (M5).
- At most 100 mutants on a line; the others are `Ignored`.
- The module writes only in directories of fsmutate, with names that start with `fsmutate-`, in the one for temporary files. Each program makes a new file next to the name that it gets, as tests can start other programs. Everything else is refused by writing nothing, and fsmutate reports a run without such a file (M3).
- Before fsmutate writes a file of the copy, it checks that no link leads out of the copy: the build can have made one.
Consequences: at least two builds for a run. On `AgentGates.Core` 712 mutants take a minute.
Deviation from plan: yes (04, section 7: the step for the line, and the second try).

## ADR-026 — Finding mutants (2026-12-21)
Context: plan 04 M1.
Decision:
- `Discover` uses `ParsedInput.fold` of FCS, which gives every expression with everything around it. A place that nothing can be changed in (section 6) is found by looking at what is around, so there is no walk of our own to keep up to date. Syntax that `fold` does not visit gives no mutants, which is safe.
- All mutators are in one file, `Mutators.fs`, because each is a few lines.
- **`a = b` as the argument of something that looks like a method or a case is left out** (`Person(Name = x)`, `Circle (radius = 1)`): the untyped tree has no difference between a named argument and a comparison, and an `if` around a named argument could change what the code means without a compile error. So a comparison directly in such a call, such as `Assert.True(a = b)` or `Some(a = b)`, has no `compare` mutant. In calls of functions with a small first letter it has one, also for a later argument (`Expect.equal x y (a = b)`), but not in those of values (`x.move (left = y)`).
- An `inline` function is left out when its source has `^T` or a constraint with `member`. That is decided by its text. Other `inline` functions have no `arith` mutants: the compiler works out which operators their types need, and another one would break the code that calls them.
- Nothing is changed in an interpolated string, also not in its expressions, because quotes are not always allowed there.
- The symbols for `#if` come from MSBuild after its targets for the framework ran, so `NET8_0_OR_GREATER` counts. Of several frameworks the first is used.
- The `if` around an expression moves the rest of its line. Code below that is aligned with something there can get another meaning, usually with a warning or an error. The run without a mutant that comes before all others (M3) has to pass on the changed code, so that this is noticed.
- An expression with more than 2,000 characters is not changed: every mutant repeats its text. A file can take one minute, and the search for `member` has no backtracking, so that a file cannot stop the tool.
- A mutant that cannot be made is listed with `Ignored` and its reason. A file that cannot be parsed is an error of the tool: its project does not compile.
- The temporary copy is part of this milestone already, because `--dry-run` reads the project (ADR-025). It has what `git ls-files` gives, tracked and untracked. Links are followed only to files of the repository that are not git's own.
- **The copy is in the directory of these tools for the user (`UserDirectory`, before that in `Baseline`), and not in the one for temporary files.** MSBuild and NuGet look in every directory above a project, and in `/tmp` another user could put a `Directory.Build.props` there. It is private: only the user can write to it (one of another user is refused, except when root runs the tool), and on Linux and macOS only the user can read it.
- A run holds a lock next to its copy. The next run removes copies without one, which a run that was killed left behind. With `--keep-temp` the copy has another name and is never removed by the tool.
Consequences: the copy has no `.git`, so packages that read it during the build (such as MinVer) find nothing there. Deviation from plan: the files of the mutators (section 7), the time of the copy (M2).

## ADR-025 — Spikes for fsmutate (2026-12-21)
Context: plan 04 M0. Tried on Windows with the fixture Calc; `RuntimeTests` repeats the parts about the test runners on both systems.
Decision:
- **Projects are read with `dotnet msbuild -getItem:Compile -getProperty:…`, not with Ionide.ProjInfo.** Ionide.ProjInfo 0.76.0 loads the MSBuild of the SDK into its own process. On .NET 8 with the SDK 10.0.4xx it ends with `FileNotFoundException: System.Runtime, Version=10.0.0.0`, and on .NET 10 with an SDK 11 with the same for 11.0.0.0: it needs a runtime as new as the SDK, and the tool also runs on .NET 8. `-getItem` gives the same files in the same order, with the SDK that builds, without a restore.
- Variables of the environment reach the code under test with `dotnet <Tests>.dll`, and with `dotnet test` for Expecto and xUnit (testhost).
- `ProcessExit` fires with all three, so what was reached is written then. A test process that is killed writes nothing; the run for the reachability is one that has to pass, so that is an error.
- F# runs the `do` of a file of a library only when a value of that file is used. `active` has to read one (`activeId`), as the module of the plan does.
- Four runs of `dotnet test --no-build` at the same time on the same output gave the right results. Workers need no copy of the output.
- F# errors have the file and the range in the binlog (the step `build` of the gate reads them already). A mutant can also cause an error in the original expression, after the mutated one: with `(if … then ("a" - b) else ("a" + b))` both operators are reported, because the first decides the type. The rollback therefore looks at the whole inserted expression.
- `mutation-testing-report-schema` 3 of npm describes reports with `schemaVersion` 1 or 2. Required are `schemaVersion`, `thresholds` and `files`; of a file `language`, `source` and `mutants`; of a mutant `id`, `location`, `mutatorName` and `status`.
- Reading a project runs code of the repository (its props and targets). It therefore happens only in the temporary copy, also for `--dry-run`, and the copy has the rules of section 4 (no links that lead out, no `.git`), with a timeout and the end of the whole process tree.
- Still required, whatever the spikes use: the names `FSMUTATE_ACTIVE` and `FSMUTATE_COVERAGE`, a coverage file in the directory of fsmutate, and a control module that refuses other places than the one for temporary files.
- Workers share the output of the build. Tests that write there can disturb each other, as they can with any parallel run; the README has to say so, with `--concurrency 1`. A run that fsmutate itself stops, other than for its timeout, has no status: it is an error of the tool.
- Tests repeat the parts about the runners and the project. The errors in the binlog get theirs with the rollback (M2), and the schema with the report (M4).
- `dotnet <Tests>.dll` takes 0.6 s for the fixture and `dotnet test` 3.8 s.
Consequences: no dependency on Ionide.ProjInfo. `-getItem` needs an SDK of 8.0.100 or later. Deviation from plan: yes (04, section 3, project loading).

## ADR-024 — Floorplan in the gate (2026-12-21)
Context: plan 03 M7. The behaviour of Floorplan 0.1.0 was tried from its repository.
Decision:
- The step makes a model of the base in its working tree (`floorplan analyze --format json`), which is kept next to the remembered results, and one of the change, and compares them with `floorplan diff --format sarif`.
- **What is old.** `diff` reports every broken rule of the new model, also old ones. The model of the base is therefore also compared with itself, and what that reports (rule and fingerprint) is left out. A module that breaks FP013 on the base and has FP001 or FP002 in the change is new again, because the fingerprint is only that of the module; SARIF has no name for it, so its file is compared. Both use the `floorplan.json` of the change, so a new rule makes nothing new of what was there; the change of the file is GATE003.
- The findings are about the change, as those of change-guard: `policy.failOn` says whether warnings fail. FP001, FP003, FP012 and FP021 are often what was asked for.
- Without a model of the base (`--no-baseline`, or a base that cannot be built) the model of the change is compared with itself, and broken rules in changed files count.
- `floorplan analyze` goes on with the output of an earlier build when its own build fails, and ends with 0. The step fails when the tool says so, which depends on its words ("The build failed"): version 0.1.0 has no other sign. The step `build` that `gate init` puts before it fails for the same code. Its exit code has to fit the result, as with change-guard.
- A run has the model of the base in memory and writes it to its own directory for the comparison, so that another run cannot change or remove what it uses. What is remembered is only for speed: a result without its model, or a damaged one, is made again. All remembered results have at most 2 GB.
- The version of the tool is not part of the name of a remembered model: `dotnet floorplan` uses the tool of the manifest, which is part of the commit of the base, or reported by GATE003 when git ignores it. Without one, `dotnet` also runs a program `dotnet-floorplan` of the `PATH`; the package makes none (its command is `floorplan`), so a person made that, and has to use `--refresh-baseline` after a change of it.
- `diff` writes places relative to the directory of the solution; the step puts that before them.
- **The name `Floorplan` on nuget.org is another package, of somebody else.** No hint of the gate installs it from there: the command names a directory as the only source. A better name for the package is a decision of the owner.
- The tests use a program that stands in for the tool. The real one was run by hand.
- The files that `catalogs` names can take effect rules away, for the change only, so they are guarded like `floorplan.json`.
- The models of the base and the change can come from two versions of the tool when the change updates it. That is GATE003, so a person looks at it; refusing to compare them would block every update.
- The gate does not check `packageSourceMapping`. The other package is no .NET tool today, so `dotnet tool restore` refuses it; see the follow-ups.
Consequences: more of the same kind of effect in a module that breaks the rule already is not reported. Deviation from plan: no.

## ADR-023 — Analyzers for F# in the gate (2026-12-21)
Context: plan 02 M6. The behaviour of `fsharp-analyzers` 0.43.1 was tried with FSharp.CognitiveComplexity.Analyzers 0.0.0-alpha.0.5, which is not on nuget.org.
Decision:
- **One run for all projects**, with one SARIF file, not one for each project as the plan says: starting the tool takes most of the time. A finding in a file that several projects have counts once.
- **When a result counts.** The SARIF has to say `executionSuccessful: true`. It says `false` when a project does not compile (the tool ends with 0) and when an analyzer crashed (it ends with -4, or with -2 when another analyzer gave an error, which hides the crash). A result that the tool could not write is empty and says `true`, and the tool can end with 0; it logs that as its own error, so a line of its log with `error:` fails the step. Another exit code than 0 needs an error in the result. All of this was tried with an analyzer that crashes and one that gives an error without a place.
- A message of FCC001 to FCC004 that is not known fails the step: a worse value would not be seen.
- It reads the `Debug` build of C# projects, which is what the step `build` makes. So the step should depend on it, as `gate init` writes it.
- `analyzers` in `gate.json` is a list of directories, from the top of the repository or in `{nuget}/`, the global packages directory that `dotnet nuget locals` names. A full path is refused: it is only right on one computer. The base is judged by the same analyzers as the change; the tool itself comes from the manifest of each.
- Messages of FCC001 to FCC004 give `metric.value`, `metric.direction` and `metric.subject`. The fingerprint has the subject, the name of the function, instead of the message, because the message has the parts that cost most, which change with the value. Findings of other analyzers pass as they are.
- **Functions with the same name in a file** (in two modules, or values without a name) cannot be told apart, as other equal findings (ADR-020): the worst is compared with the worst. When one gets better and the other gets as bad, nothing is new. The message has only the name, and its format is a contract, so the repair is a longer name there (follow-up). Failing for such files would be wrong for overloads, which are common.
- What is remembered of the base depends on the content of the analyzers, also for a package: one can be built again with the same version.
- FCC001 to FCC004 have documents in `docs/gate-rules`, because the tool describes no rules in its SARIF.
- A project has tests when its file refers to `Microsoft.NET.Test.Sdk` or sets `IsTestProject`. A change can do that to a project to hide it; a person sees it in the diff. (Replaced by ADR-041.)
- `fcc.json` is one of the files of GATE003: it has the limits.
- The tests use a program that stands in for the tool, with its exit codes and SARIF. The real one was run by hand on 2026-12-21: a function from 9 to 14 was one regression "was 9 on the base". A test with it needs the package on nuget.org.
Consequences: a comment `// fsharpanalyzer: ignore-line` silences an analyzer; change-guard reports it since ADR-034. Deviation from plan: yes (one run for all projects; the stand-in).

## ADR-022 — Agents and the gate on itself (2026-12-21)
Context: plan 05 M6. The hooks of Claude Code were read at https://code.claude.com/docs/en/hooks on 2026-12-21.
Decision:
- The event is `Stop`. Exit code 2 keeps Claude going and gives it the standard error; every other code but 0 is an error that does not. So the hook turns 1 of the gate (something got worse, or a step could not do its work) into 2, and 2 of the gate into 1: when the gate itself cannot run, Claude can rarely repair that. `Stop` has no `matcher`, and `timeout` is in seconds.
- Claude Code ends a row of eight continuations itself, so the hook does not look at `stop_hook_active`.
- The hook lets Claude stop when the gate could not run. It is help for the agent; the documents say that only CI together with a review counts, and which files need the review. The gate in CI comes from the manifest of the change, so it cannot guard that itself.
- Tests take the snippets out of the documents: JSON is parsed, configurations are read by the gate, commands are parsed with its options, and the shell part of the hook runs with every exit code. The YAML is not parsed.
- CI runs the gate on this repository as soon as `gate.json` is there. It has no step for change-guard, which CI runs from its own build before it. The file comes in a change of its own (branch `feature/gate-own-config`), which fails on purpose until a person has looked at it. A configuration with another name, given with `--config`, would get around that.
Consequences: the acceptance "CI on the branch runs the gate on itself and passes", and the tag, wait for that change. Deviation from plan: no.

## ADR-021 — Hints, init, explain, doctor, package audit and markdown (2026-12-21)
Context: plan 05 M5.
Decision:
- Each rule of the gate has a document in `docs/gate-rules`, which is part of the tool. `gate explain` prints it, and the hint in the reports is its section "How to fix it". The SARIF of change-guard now has that section of its own documents as help text, so the gate has hints for its rules without a copy. `gate explain CG001` asks change-guard, and other rules are looked up in `.gate/last.sarif`.
- **`gate init` writes only steps that can run.** The step for change-guard, or for the format of F#, is left out when its tool is not installed, and the output says so with the commands that install it. A configuration that fails at once would not pass on a clean checkout, as the plan asks. With several solutions at the same level, a person has to choose one with `--solution`.
- `gate init` cannot make its own file accepted: the first change of `gate.json` is GATE003 until it is on the main branch.
- `gate doctor` ends with 2 when there is a problem. change-guard that is not installed is one, also when no step uses it.
- **`nuget-audit`** runs `dotnet list package --vulnerable --include-transitive --format json`, **on the base too**, and compares the results: GATE040 is new when fewer projects had the package in this version on the base. Comparing project files, as the plan says, can be fooled: a name can be in a property, an imported file can have any name, and nothing there says where a transitive package comes from.
- Without a result of the base (`--no-baseline`, or a base that cannot be looked at) every vulnerable package counts as new, and the report says so.
- What was found on the base is remembered until the end of the day (UTC), because advisories are published at any time. An advisory that is published between both looks can count as new; `--refresh-baseline` repairs that.
- An error in the output of `dotnet` fails the step. A warning is GATE041, a warning that is compared as the others: a change that makes the audit less complete does not pass.
- `NuGetAudit`, `NuGetAuditSuppress` and `RestoreSources` in a project do not change what `dotnet list package` reports (tried with SDK 10.0.405).
- The markdown report writes every special character of a tool as a number, so that nothing in it is a link, HTML or a mention. It is added to `GITHUB_STEP_SUMMARY` in every format; a problem with that only gives a message.
- Output for another program is UTF-8 on every system, for both tools. On Windows it had the code page of the console, which changed letters such as `å` in file names.
- `init`, `explain CG…` and `doctor` start `dotnet` and its tools in the repository, whose tool manifest and `global.json` choose them. That is the trust of a build (§4).
Consequences: a run of `--full` needs the network for the base too. A configuration of `init` with the change-guard step is run by the test of the packages. Deviation from plan: yes (how the audit compares; steps that `init` leaves out).

## ADR-020 — How the gate compares with the base (2026-12-21)
Context: plan 05 M4 asks for a baseline of the merge-base, from a working tree in a temporary directory, with a cache.
Decision:
- `build`, `format` and commands with `baseline: true` run on the base before any step runs on the change, so that no code of the change ran yet. `gate.json` is that of the change (GATE003 reports a change of it).
- **The working tree is in the directory of the user** (`%LOCALAPPDATA%/agent-gates/worktrees`, `$XDG_CACHE_HOME` or `~/.cache`), not in the temporary one. MSBuild, NuGet and others read files from all directories above, and on Linux every user can write to `/tmp`.
- The gate refuses its directories when they are links (the top one may be one) or when other users can write to them. A link in the place of a working tree is removed, and what it leads to is not touched.
- **No `git worktree prune`.** It forgets every working tree whose directory is missing, also one of the user on a drive that is not connected. The gate removes those with its own name for this repository directory: when it ends, also when it is cancelled, and at the start of the next run what a killed one left. Another working tree of the same repository has another name, because a gate can be running there.
- The name of a remembered result is a hash of the git directory, the working tree, the remote, the commit, `gate.json`, the version of the gate, the installed SDKs, the system, the step, and path, size and time of the programs of commands. Remembered results are used when all steps of the run have one, because steps can need each other. A step that failed on the base is not remembered. A dependency without a baseline, such as `test`, does not run on the base and does not hold back the steps that depend on it, as with `--only`. Results are redacted before that. Older than 30 days are removed, and more than 1,000.
- The same user can change remembered results, also with the code of a step. That is the trust of a build (§4); CI starts without them. The report does not say that a result was remembered, because the plan wants the same output. A mark in the file would not help: who can write there can read its key too.
- **Equal findings are counted.** Two in a file with the same tool, rule and fingerprint, where the base has one, are one old and one new; the one on a changed line is the new one. When a change removes one and adds an equal one to the same file, nothing is new: nobody can tell that from a move.
- Findings of the base are only counted as fixed when the step could do its work on the change.
- A measured value that got worse is a regression and says "was 12 on the base".
- A fingerprint of the gate itself has no path of the repository directory in it, and old findings follow a renamed file. A tool with its own fingerprints decides that itself.
- Fingerprints with a secret in them are replaced by a hash instead of being redacted, so that two of them do not become one.
- **A step that cannot run on the base** (it does not build, or a tool is new) uses the changed lines as without a baseline, and the report says so. Failing would leave no way to repair a broken main branch. When there can be no working tree at all, the gate stops and names `--no-baseline`.
- Filters are off in the working tree, so files of Git LFS are pointers there. Submodules are not checked out.
- On Windows, `core.autocrlf`, `core.eol` and `core.longpaths` of the system configuration are now used by all calls of git, unless the user or the repository sets them. Git for Windows has them there, and without them the base would have other line endings than the change.
Consequences: deviation from plan: yes (place of the working tree; no prune).

## ADR-019 — How the test and diff-coverage steps work (2026-12-21)
Context: spike T3.1, with the SDKs 8.0.112 and 10.0.405, xunit 2.9.3, Expecto 10.2.3 and coverlet.collector 6.0.4. With `--logger trx --collect "XPlat Code Coverage" --results-directory <dir>` both SDKs write one TRX file for each project and framework in `<dir>` and `coverage.cobertura.xml` in a directory with a random name below it, and again below `In/` for some. Expecto has the stack trace in the message, and `StackTrace` is missing. A test host that crashes gives exit code 1 and a TRX file without results. A project without tests gives exit code 0. A collector that is not installed gives only a warning. In a report of coverlet the source is the root of the disk and the file names start there.
Decision:
- `dotnet test --no-build` only when a builtin `build` step on which the step depends is part of the run. Otherwise, as with `--only test`, `dotnet test` builds: the tests could be those of an older state.
- **The exit code decides.** 0 without a test that ran fails the step, as does 1 without a failed test (a crash, or a build that failed) and every other code. Every outcome in a TRX file that is not known to be harmless is a failure.
- `GATE020` is an error for each failed test, always new. Its place is the first one of the stack trace that is in the repository; `/_/` is the top of the repository in builds that are the same everywhere (`ContinuousIntegrationBuild`). This holds for the results of every tool, when the file exists.
- Microsoft.Testing.Platform is known by `test.runner` in the `global.json` at the top, and fails the step. Projects that use it in another way write no TRX file; that fails the step too, unless other projects have results.
- Coverage is only collected when a `diff-coverage` step of the run depends on the test step. The test step reads the reports, and gives them to that step in memory: a report of an earlier run is never used, so `--only diff-coverage` fails. No report at all fails it too.
- A line is covered when one report says so, for any framework test project or test step. A file name that can mean two files of the repository fails the step, and so does a report that names more places outside of the repository than are looked at (ADR-016): a changed file that is not found would look like one without data.
- `GATE030` is one error when fewer than `threshold` percent (or `policy.newCode.diffCoverage`) of the added lines in the reports are covered. It is counted with whole numbers and shown rounded down, so 79.96 % is not shown as 80 %. No added line in a report is enough.
- `GATE031` is a note for each changed source file that is in no report. Coverlet leaves out test projects, so changed tests are always among them.
- Results are deleted after reading; they name the user and the computer. They may have 100 MB each, 500 MB together, 20,000 files and 100 elements in each other: reading 100,000 took two minutes.
Consequences: what is excluded from coverage (`[ExcludeFromCodeCoverage]`, run settings, a test project without the collector) lowers what is checked, and only the last one leaves a note. The results are as honest as the tests: these can write what they want into the directory with the results. Deviation from plan: no.

## ADR-018 — How the format and change-guard steps work (2026-12-20)
Context: plan 05 M2 names the tools. Their behaviour was tried with SDK 10.0.405 and Fantomas 8.1.3.
Decision:
- `dotnet format --verify-no-changes --report` ends with 2 when files would change, and the report has their full paths. One `GATE010` error for each file, without a line, so that it is new when the change touches the file.
- `dotnet fantomas --check .` has no report for programs: lines that start with `!` are files to format, with `x` files that it cannot read. A line that starts like that and says something else fails the step. It also looks at files that git ignores, so only files that git knows count. A known file that it cannot read fails the step.
- Change-guard runs as the installed tool and writes SARIF. All of its findings are new (§7.2): its errors fail the gate, its warnings only with `policy.failOn: warning`. Those that do not fail are in the count of notes.
- **Its base is `--since` of the person, or else the main branch** (`origin/HEAD`, `origin/main`, `origin/master`, `main`, `master`, the first that exists), never `since` of `gate.json`: a change that sets that to HEAD would hide itself. A local main branch that is HEAD is refused, because commits on it would not be checked; `--since HEAD` says that only uncommitted changes matter. A branch of the server that is HEAD is fine: that work was pushed.
- **`GATE003`: the gate itself reports a change of the files that decide what it runs,** in every run and whatever the steps are: `gate.json`, the tool manifests, `NuGet.config` (another package under the same name) and `global.json` (`sdk.paths` can name another SDK) at the top, and response files of the build and `.fantomasignore` anywhere. No step can do this: a change could remove the step, or replace its program. It uses the base of change-guard and no other: without one, as on a local main branch in a repository without a server, the gate stops and asks for `--since`. One that git ignores is reported too, because it is in no diff: at the top, in `.config/`, and in every directory with a known file in it or below it. Others, such as those of downloaded packages, are not looked for, because nothing that is built is there. `--accept-gate-change` is for a person who looked at all of them: they stay in the SARIF report as warnings, the text report counts them as notes, and CG091 is turned off. When there was no base to compare with, the report shows that and why, as a skipped step; other errors of git stay tool errors. Nothing technical stops an agent from using it. Never put it into a script or a workflow.
- Not guarded on purpose: `.editorconfig`, which change-guard reads for what it says (CG004).
- Who can run git can move branches, also `origin/main`, and so the base. A local run cannot prevent that. CI has to give `--since` itself.
- The exit code of change-guard has to fit its result: 1 with an error, 0 without.
- `GATE002` is the reason of a failed step when `dotnet` says that it does not find the tool, and not a finding, as `GATE001` in ADR-017.
Consequences: a repository whose changes start from another branch than its main one gets more findings from change-guard, unless `--since` is given. Deviation from plan: yes (base; `GATE002` is no finding).

## ADR-017 — How the build step reads a build (2026-12-20)
Context: spike T2.1. MSBuild.StructuredLogger 2.3.269 read the logs of the SDKs 8.0.112 and 10.0.405, for C# and F#, with code, file, line, column and project.
Decision:
- `BinLogReader.Replay` with its warning and error events. A log of about 400 KB takes about 30 ms. A file that is no log throws one of many exceptions, so all of them are caught.
- **Always `--no-incremental`.** The second build of an unchanged project had no warnings in its log, because nothing was compiled: the gate would have passed when it was run twice. This costs a full build each time.
- A project with several target frameworks says everything once for each. Equal findings count once.
- **A build that fails always fails the step,** whatever its errors are about: a change can break a file that it does not touch, and that error is on no added line. The step lists up to 20 errors. `GATE001` is the reason when the log has no error or there is no log; it has the last lines of the output. It is the reason of a failed step and not a finding, because a finding without a place counts as old.
- No build servers (`-nodeReuse:false`, no shared compilation): they outlive the build and keep its output open.
- The library that reads the log is told to use its English texts: for a neutral language, as on many Linux systems, it has none and reads nothing.
- The library that reads the log goes on after an error, without the part that it could not read. The step fails then, and also when the log has no end: warnings could be missing. After an upgrade of the SDK the step can therefore fail with "could not read all of the log of the build"; it needs a newer version of the gate then.
- The log has a random name. MSBuild writes that name in the log, and a log without it is refused: a program that an earlier run left behind cannot have prepared one. One that watches the directory and changes the log of this build is not found; that needs job objects or process groups (ADR-006).
- The log is in `.gate/run/<id>/` and is deleted after reading. It may have 200 MB, which is compressed: one that is made to grow when it is read can still use up the memory. The build runs code of the repository, which can do that anyway.
Consequences: deviation from plan: yes (`GATE001` is no finding).

## ADR-016 — How the gate runs steps and classifies without a baseline (2026-12-20)
Context: plan 05 M1 leaves open when a command step has failed, what a SARIF path may name, and what §7.3 means for findings about a whole file and for notes.
Decision:
- Order: that of `gate.json`, except that a step comes after those it depends on. `--only` runs exactly the named steps, in any mode; a dependency that is not part of the run does not block them.
- A command step works in `.gate/run/<id>/`, emptied before each run, so an old result is never read. Links at `.gate`, `run` or `<id>` are refused. `.gate/.gitignore` keeps the directory out of git, also before `gate init` exists.
- With `produces.sarif`, exit code 1 is accepted when there are findings, as linters commonly do. Exit code 1 without findings, and any other non-zero code, fails the step; its findings are still reported. Without `produces`, every non-zero code fails it. The report shows the last 20 lines of its output.
- A step inherits the environment: tools need it (private feeds, SDK locations), and a step is code of the repository, as in `dotnet build` (§4). Values are kept out of the reports instead: those of variables with a name that commonly has a secret, anywhere, and those of all variables where they are printed as `NAME=value`. This holds for every text of a tool: output, reasons, messages, rules, names and paths. A secret with several lines is also found line by line, and one with characters that are not printed is found as it is printed. A value that is an address with a password counts as a secret under any name. Not found are a secret that a program encodes or splits, and one, or a line of one, with fewer than 8 characters.
- Any unexpected error in a step fails that step only.
- One gate runs in a repository at a time (`.gate/lock`); a second one is a tool error.
- The SARIF file must be an ordinary, non-empty file in the output directory, with no link on the way, at most 100 MB and 100,000 findings. A path in it that is not in the repository is dropped; the finding stays, without a place, and so counts as legacy (§7.3: it is not on an added line). Generated code and package sources are such places, and failing on them would leave no way out before there is a baseline. The reports count them (`unplaced`), and those that name no place at all (`withoutPlace`), so that a tool that names its files wrongly is noticed.
- Looking for the files of a result happens after the time limit of the step, so it has a limit of its own: 50,000 parts of paths outside of the repository, counted before they are looked at. Above it the step fails. A path of more than 4,096 characters is not looked for and counts as `unplaced`. Three paths with 700 directories each took six minutes without a limit. Redaction has none, because it is linear and a result is at most 100 MB: about 2 s for 10 MB with 300 variables.
- On Windows and macOS, names that differ in case only are one file.
- §7.3: a finding is on an added line when its first line is. One about a file as a whole is new when the change touches the file. All lines of untracked files are added. Findings of level `note` never fail the gate and are counted as `notes`. New warnings do fail it, as §7.3 says. `policy.failOn` is only for the warnings of change-guard (§7.2) and gets its meaning with that step (M2).
- The report says `no baseline` in both formats. Messages are cut at 2,000 characters, except in SARIF. Agent output also has `classification`, `skippedSteps`, `counts.notes`, `counts.unplaced`, `counts.withoutPlace`, and a `notice` that text from tools is data; `counts.fixed` comes with the baseline (M4).
- Changes are read from git before the first step. Files that git was told to ignore (`skip-worktree`, `assume-unchanged`) are a tool error, as in change-guard.
- Builtin steps fail with "cannot run yet" until their milestone: what did not run is never a success.
- Safe writing of reports moved from change-guard to `Core.OutputFile`.
Consequences: a tool that reports paths relative to another directory than the top of the repository has only legacy findings; the README must say so (M6). Deviation from plan: yes (notes do not fail, §7.3).

## ADR-015 — `gate.json` is checked beyond its syntax (2026-12-20)
Context: plan 05 §6 lists the checks for step ids, dependencies and unknown names, and says nothing about several other cases.
Decision:
- A step that runs in a mode in which a dependency does not run is an error. Otherwise it would depend on something that never happened, or the mode would be wider than it says.
- A step may depend on a later one; the runner (M1) puts dependencies first.
- An id has lower case letters, digits and `-`, and is not the name of a device on Windows: it is the name of a directory.
- The file that a command produces is in `{out}/`, so that no other file is taken for a result. Its names must be usable on every system: no device, stream, `\\` or second `{out}`.
- **Builtins take only the arguments that are listed for them:** `--scope <glob>` for `change-guard`, nothing for the others yet. The plan passes `args` on as they are, but then `gate.json` could give `--accept-config-change` or `--since HEAD` to the step that guards it. A milestone that needs an option adds it.
- A `gate.json` at the top of the repository that is a symbolic link is refused.
- `modes` defaults to both. `threshold` belongs to `diff-coverage` only, `produces` and `baseline` to commands only.
- The reader and the schema are tested with the same examples.
Consequences: some files that the plan does not forbid are refused. Deviation from plan: yes (§6: `args` of builtins).

## ADR-014 — Configuration file, output files and running on this repository (2026-12-20)
Context: M6 adds `.changeguard.json`, SARIF, `--output`, and the gate on its own repository. The change that is checked can contain the configuration.
Decision:
- **The configuration comes from the version that is checked,** as §5 says, not from the base. Both are safe, because every change of the file is an error (CG090); with the base, a person could not try a change out. Therefore git has to see the file: one that is ignored, has another case in git, or is a link is a tool error. A file of the repository that `--config` names is guarded in the same way; one from outside is the business of the person who names it.
- **CG090 in `rules` has no effect, and the run says so on the standard error.** Refusing it would end the run without the CG090 finding that the plan asks for. An exception for it is refused. CG000 cannot be switched off, because "not checked" would become "fine" everywhere; it can be excepted for a path. This is beyond the plan, which only protects CG090.
- **Git can be made to miss a change.** Files with `--skip-worktree` or `--assume-unchanged` are a tool error for the working tree, also in a sparse checkout, which has to use `--head`: the flags would hide any edit from every rule. And when git reports no change of the configuration, the text that was used is compared with the base.
- **A severity in the configuration replaces every severity of the rule,** also of findings that are a warning or a note by default. One value for a rule is what people expect; the alternative, a cap, would need a second setting.
- **Exceptions leave a trace:** the summary and the JSON report say how many findings they cover.
- **Strict reading** is in `Config.fs` of Core, so that the gate runner can use it. All errors are collected, at most 20. Globs that cannot match anything are errors, also for `--scope`.
- **`--output` does not go through a link in the repository,** nor into `.git`: the change could point the link anywhere. The summary goes to the standard error, so that a log says why a run failed.
- **The gate on this repository** runs in CI for every branch but main, with the tool built from that branch, and without a configuration file: adding one would itself be an error. The 17 CG025 errors in the code of M5 are in main already and are not reported again. New code has to name its cases, or say what is ignored. A branch could weaken the tool that checks it; its own tests and the review are what guards against that.
- **The speed test** has the limit of the plan (10 s) on Linux and 30 s elsewhere. Measured in CI: under 1 s on Linux, 8 to 12 s on Windows, where each git process costs about 0.1 s.
Consequences: a repository that adopts the tool needs one run with `--accept-config-change` when it adds the file. Deviation from plan: yes (CG000; `allowed` in the reports; a summary line with `--output`).

## ADR-013 — Project files, solutions, analyzer configuration and change shape (2026-12-19)
Context: CG003–CG005, CG040–CG042, CG050, CG051, CG060, CG061 and CG090–CG092, and the M4 findings that tests can be switched off in project files and solutions without a report (S8, S9). MSBuild must never be run on the code of a change, so nothing is evaluated.
Decision:
- **Reading XML.** `XmlReader` without DTDs and without a resolver, at most 100 levels deep and within the size limit of every scan. Malformed XML, a DTD, or a declared encoding that is not like UTF-8 is a CG000 error. Everything counts whatever its condition is, also in targets and `Choose`.
- **CG003 compares what files say, not lines.** A setting is new when no file that applied here had it. So moving one from a project to `Directory.Build.props` is reported (it now applies to more projects), the other way round and from project to project is not. Removing `TreatWarningsAsErrors` counts like setting it to false, unless a file above still sets it. When only the condition changed, or the value is another property, it is a warning. Beyond the plan: `AnalysisLevel`, `WarnOn`, `OtherFlags`, rule sets, imports with unusual extensions, and a `Directory.Build.props` that keeps the one above from applying.
- **Packages.** One CG040 for each package, not one for the reference and one for its `PackageVersion`. Moving versions to `Directory.Packages.props` is silent, SDKs from packages count. CG041 also compares properties that end in `Version`. CG042 reports a reference that moves to another project, because it is new there; §3 only exempts moved code.
- **CG004** compares by section. The same setting in a narrower section, or further down, is not new. `generated_code = true` and a nested `root = true` are warnings. Bulk severities count when they are lowered at all.
- **Where a test runs (S8).** Each test file has a place: compiled by a project in a solution, by a project in no solution, by one with `IsTestProject` false, or by none. A test only stands for a removed one when its place is at least as good. In the head only solutions count that the base had, unless one of those is gone; otherwise a change could give its decoy a solution of its own. A repository without a solution treats every project as run.
- **New projects (S8).** Tests that move to a project which is new in the change give one finding for the project: a note when it is in the solution and refers to a test library, else a warning. An error would block ordinary work, and silence is what S8 was about.
- **Unchanged test files (S9).** When a project file, a shared file, a solution or the list of projects changes, the place of the test files below is worked out for both versions. Files that got worse are scanned and reported as CG034, one finding for each project and reason, with the tests. What cannot be told is a warning. A changed shared file that no test project is seen to import, but that removes source files, is a warning too. At most 2 000 unchanged project files are read; above that the run says so.
- **Tests outside of the test projects (S10/N2).** CG000 is a warning when tests were removed, skipped, focused, made conditional or lost assertions there, and names them. A file that was merely changed stays a note, because such files are often not tests at all, and nothing got worse.
- **`*Test.csproj` (N1).** `Globs` ignores case, so `Contest.csproj` matched. The default patterns for names now need a capital, or no letter before: `FooTest` and `my-test` match, `Contest` and `Latest` do not. `unittest(s)` and `integrationtest(s)` in lower case were added. The same holds for the plural patterns.
- **CG061.** `return`, `let` and `var` count only at the start of a line, and the last two only with a `=`; the plan says "contains", which many sentences do. Documentation comments do not count, because they have examples.
- **CG060** is case-sensitive and covers C# and F# comments.
- **CG090 and CG091** are about the files at the top of the repository only, whatever their case, because others are not used. `--accept-config-change` is the only thing that turns CG090 off.
- **Linear work.** Patterns are matched with the non-backtracking engine, at most 200 for a project; with more the answer counts as uncertain, which is a warning.
- **Not shown harmless means reported.** (Added 2026-12-20; replaces "a warning" for what cannot be told in the three points about projects above.) Each test project is worked out for both versions: switches, source files, packages with their assets, imports, SDKs, targets and solutions. Everything that cannot be interpreted becomes a doubt with a key, which contains the text and every property that it depends on, also indirectly. Doubts with a key that the base did not have are errors; the others are silent, so old repositories with unusual set-ups are not flooded. One pattern for each trick was the alternative, and always misses the next one. The price: an unusual but harmless change of a test project (a condition on a test package, a new SDK) needs a person.
- **What runs tests** is a fixed list of frameworks with the packages that each needs. A set-up that is not in the list is unknown: silent when it was unknown before, an error when a known one was lost or something with a name like a test library is gone (when nothing has such a name: any package that is not known to run nothing), a warning for a new project.
- **Targets** are judged by what they do, not by how they are called, except when they replace a target of the SDK; those names are in `SdkTargets.txt`, taken from the SDK 10.0.405 and the test packages. The list was checked against the targets that a `dotnet test` of a small xunit project runs: many with "pack" or "clean" in their names do, such as `CollectPackageReferences` and `IncrementalClean`, so targets for publishing, packing and cleaning are known by whole names. Judging by names alone made errors of targets that only print a message, and missed others.
- **Solutions without a list of configurations** build no project (checked with `dotnet build`). They count as building everything when they were like that before. A project without a `.Build.0` line for a configuration is silently left out there; a configuration that the solution does not have is an error of MSBuild (MSB4126).
- **Moves.** The project that receives tests, or holds the copy that excuses a removal, is compared with the one they left. A project counts as the same one in another place only when the old one is gone and the name is equal; its contents are compared all the same.
- **The order of MSBuild** was checked with `dotnet msbuild -pp`: the nearest `Directory.Build.props`, `obj/<project>.*.props`, `Directory.Packages.props`, the project, its `.user` file, `obj/<project>.*.targets`, the nearest `Directory.Build.targets`. CG003 uses the same rule for the nearest file.
- **CG004 for severities that are gone.** The plan only counts changes to `none`, `silent` and `suggestion`. A raised severity that is reset or deleted is reported as a warning, like a protection that is "no longer set" in CG003; what the analyzer does by default is not known.
- **Bounded work.** Working out projects stops after a fixed amount of work; the projects after that are in doubt. Parsed files are shared between projects.
- **Every input** from which it follows that a test is compiled and run by `dotnet test` in CI, and the worst that the rules say about a test project with tests when a change adds, changes or removes it, puts it under a condition, makes it unreadable or exceeds a limit. `InputTests.fs` checks every cell. A dash means that there is no such case; a file above the size limit of a scan is always an error (CG000).

| Input | Added | Changed | Removed | Under a condition | Not readable or computed | Over a limit |
|---|---|---|---|---|---|---|
| solution | nothing | error | error | – | error | – |
| solution filter | warning | error | warning | – | error | – |
| configuration | nothing | error | nothing | – | error | – |
| project | nothing | error | error | – | error | – |
| SDK | error | error | error | error | error | – |
| import | error | error | error | error | error | error |
| property | error | error | error | error | error | error |
| source item | error | error | error | error | error | error |
| package | error | error | error | error | error | – |
| symbol or framework | nothing | error | error | error | error | – |
| target | error | error | nothing | error | error | – |
| response file | error | error | warning | – | error | – |
| run settings | error | error | error | – | error | – |
| runner configuration | error | error | error | – | error | – |
| global.json | error | error | error | – | error | – |

  "Error" is for a change that matters, such as a filter in run settings; harmless ones are in docs/rules. Why some cells are weaker: a new solution, filter or project takes nothing from what runs already; a filter or configuration that is gone makes a build that names it fail; a framework is only a loss for tests that it no longer compiles; what a removed target or response file was needed for is not known (a limit of CG034); and an ordinary clean-up should not be an error.
Consequences: limits are in docs/rules, above all conditions, computed names, imports from outside of the repository, `.slnf` and `.runsettings`. Deviation from plan: yes (§3: CG042 for moved references, severities of CG003 and CG004 for what cannot be told; CG004 for severities that are gone; §6: CG061 words only at the start; more properties and default globs).

## ADR-012 — Test integrity: matching, `#if`, unchanged files, settings (2026-12-19)
Context: plan 01 §6.4 matches tests by identity. Identities are not unique, a test can be behind `#if`, and the author of the change may want to weaken tests unnoticed. Facts checked with experiments: FCS gives `testCase "x" <| f` and `f |> testCase "x"` as infix applications, keeps `%%` and drops the second `{` in interpolated strings, and gives `test "x" { }` an empty record as its argument; Expecto 10.2.3 also has `testCaseWithCancel`, `testTheoryAsync`, `testTheoryTask`, `testPropertyWithConfigs`, `etestProperty`, `[<PTests>]` and `[<FTests>]`; the in-memory directory of `FileSystemGlobbing` resolves paths with `Path.GetFullPath`.
Decision:
- **Matching.** Tests of the changed test files are matched one to one, so removing one of two with the same identity is noticed: first with equal code, then by identity from the strongest to the weakest (compiled always, not skipped, most assertions), so that a hollow or skipped copy is compared with the real test. Last, the same name and the same code under another namespace, class or module is a moved test. Without this, every F# test that moves to another file would be CG030, as two files cannot have the same module. The price: tests with the same name and code in several classes can hide that one was removed while another was added.
- **Unchanged files.** They have the same tests in both versions, so counting does not need them. They are only searched for removed tests, and only a test with the same identity *and* the same code excuses a removal; otherwise removing one of two different tests with the same name would be hidden. `git grep` finds the files that contain the name (and, when there are many, the class or module); only those are parsed. Limits: 500 names, 5 000 files, 60 s for starting work, 20 s and `maxTimeouts` as elsewhere. Whatever is not found, for any reason, is reported as removed, with the reason. So an unchanged file that cannot be scanned never breaks a change that removes no test. Remaining hole: the copy was there before the change as well, so a test that ran twice now runs once, and a copy added in an earlier change hides the removal. Excusing only when the head has more copies than the base would close it, but an unchanged file always has equally many, so it would excuse nothing, against the plan's acceptance item for tests moved to an unchanged file.
- **Compiled or not.** A C# file counts as compiled when a `.csproj` or `.shproj` is in or above its directory, an F# file with an `.fsproj` or `.shproj`; directories are compared with case. The project list of the base is used for the base, that of the head (for the working tree: tracked and on disk, or untracked) for the head. A test that had a project only matches a test that has one, in changed and unchanged files; a file that had a project and has none now is CG034 as well. Files that had no project are compared as before. Whether the project is in the solution, and `Compile Remove`: see ADR-013.
- **Test files.** Only files in test projects count, on both sides. The project files for `**/*Tests.fsproj` are taken from both versions, so renaming a project does not turn its tests into ordinary code. Added to the defaults of the plan: `**/*Test.fsproj`, `**/*Tests.csproj` and `**/*Test.csproj`; without them a C# project such as `src/FooTests` was not looked at. A changed file with tests outside of the test projects gets a CG000 note, so that this is never silent. An Expecto test with a computed name is not enough for the note.
- **`#if`.** A test is the same in two combinations of symbols when identity and position are equal. `Condition` is empty when every combination has a test with that identity; if the branches of an `#if` have one each, the one with the fewest assertions stands for them. A test that becomes conditional is CG030. A conditional test that gets another condition is CG030 as a warning: it is usually a new target framework, but can switch the test off. Assertions are counted per combination, and neither the lowest nor the highest count may fall. A test is skipped when one combination skips it; that the last one does is reported too.
- **Skips and focus.** Reported once per place (attribute, list, call), when it affects a test that was not skipped, or when there are more for the same name than before. `Assert.Skip` and the like are not assertions.
- **CG034** covers every file in a test project, as the plan defines test files, so also project files and data. Source and project files renamed to another kind of file count as deleted.
- **Not tests:** code in comments, strings, quotations, `#if false`, interfaces, local functions, other tests, and functions of other modules.
- **Files that cannot be scanned:** CG000 as before. Tests found until then are compared, the rest are removed. This also holds for F# files with a syntax error, where CG000 is only a note.
- **Settings.** `Settings` holds the globs and assertion patterns with the defaults of the plan, and functions to change them; `Collect.run` takes it as input. Reading `.changeguard.json` (strict parsing, `allow`, schema) is M6. `Globs` in `AgentGates.Core` ignores case on every platform and does not touch the file system. `isInTestProject` (ADR-010) is gone; CG023 uses the same globs.
- **Assertion patterns** match the names of a call without arguments, so `x.Should().Be(1)` is one assertion and `x.Should()` none. `Assert.*` also matches `Xunit.Assert.Equal` and an alias. `Verify(*)` is only an unqualified `Verify`. Added to the defaults of the plan for Moq: `*.Verify(*)`, `*.VerifyAll(*)` and `*.VerifyNoOtherCalls(*)`. A call counts once, however many patterns it matches. The type is not known, so `rsa.Verify(data)` counts too.
- **Deep paths.** `FileSystemGlobbing` recurses for each directory: 2 000 directories fit in a stack of 1 MB, 4 000 end the process. `Globs.isMatch` refuses paths with more than 500 directories or 4 096 characters. `Collect` ends the run with an error for a changed file or a project with such a path; an unchanged file is not searched, and the finding says so.
- **Fingerprints.** Findings with the same rule, file and test are numbered in source order; the first has no number.
Measured again in M5 on 5 000 generated test files (18 MB, half of them F#, in 100 projects and a solution; Windows, 8 cores): 2.5 s without removed tests, 4.1 s with 15 removed, 4.7 s when a name is in every file. The files are not those of M4 (19 MB; 2.6 s, 4.7 s and 8.4 s; 31 s before the class or module was searched for too), so the times do not show that the search became faster. New in M5: 4.8 s when a project excludes one file, 25 s when one shared file excludes all 5 000. Peak memory was 73 MB with removed tests and 269 MB in the last case.
Consequences: the rules cannot see whether a test runs or what an assertion checks; the limits are in docs/rules. Deviation from plan: yes (§3 and §6.4: a test moved to another namespace or module with the same code is not removed, and one of several tests with the same identity is; §6.4: CG034 for files renamed to another kind or moved away from every project; §6.4: more default globs and assertion patterns; §7: unchanged files are searched only for removed tests).

## ADR-011 — Every `#if` branch of a C# file is scanned (2026-12-19)
Context: C# files were parsed with none and with all of the tested symbols defined, so code behind `#if A && !B` was neither scanned nor reported (ADR-009, M3 security review). Facts checked with experiments on Roslyn 5.13.0:
- `#` may follow only white space on its line (`SyntaxFacts.IsWhitespace`); after code or a comment (`/**/#if`) it is error CS1040 in active code and plain text in inactive code. White space may follow `#`. The keyword takes no escapes, comments or other case. Lines end at '\n', '\r', U+0085, U+2028 and U+2029, not at '\v' or '\f'.
- Roslyn defines no symbol by itself that we know of (tried: `DEBUG`, `TRACE`, `RELEASE`, `NET`, `NET10_0`, `CSHARP`, `SCRIPT` and others).
- An identifier that reads as a boolean in any case (`True`, `FALSE`, `tr\u0075e`) is that constant, whatever is defined. `\u0041` is `A`. `@A` is an error.
- `#define` and `#undef` override the symbols passed to the parser, from their line on, when their branch is compiled.
- The tree lists the directives in inactive code as well.
- Roslyn recurses without a guard in conditions: 1 000 000 parentheses or 660 000 `==` overflow a 256 MB stack and end the process. It does so for misplaced directives too (`class C { } #if (((`).
Decision:
- Every combination of branches that some set of symbols compiles is scanned once, in C# and F# (shared in `Conditional.fs`). Seeing every branch once is not enough: `catch {`, `#if !A`, `Log();`, `#endif`, `#if B`, `Log();`, `#endif`, `}` is empty with only A defined (review round 1). The search decides one symbol at a time, and only symbols that the next branch depends on. Branches that no set reaches are ignored, as no project can compile them.
- Limits: 256 combinations and 32 symbols per file, 1 000 branches, 10 000 nodes in one condition. Beyond them the file is CG000. The symbol limit is for conditions that need many sets to be tried although they give few combinations; with 32, the time limit ends such a search. It was 16 first, but that refused an `#elif` chain over 17 target frameworks, which has only 18 combinations. The size limit is needed because a definition that depends on others can double the condition each time.
- Measured on the 580 C# and F# files with `#if` found on one development machine (12 `.cs`, 568 F#, of which 456 are Fantomas test cases): no file exceeds these limits, nor the first choice of 64 combinations and 12 symbols. 256 was kept because it leaves room for files outside this sample, and the time limit still bounds the scan. 58 F# files were CG000 for other reasons, all of them Fantomas test cases: 52 do not parse with every side of `#if`, and 6 hide directives in a string or comment. All 580 took 10 s together; the slowest were FSComp.fs (1 MB, 1.8 s) and lex.fs (1.1 MB, 0.7 s). The C# sample is small.
- `#define` and `#undef` are followed, not refused, because `#if X` / `#define Y` / `#endif` at the top of a file is common. After such a line the symbol stands for a condition on the outside symbols.
- Every parse must see the same directives at the same positions as the first one. A string or comment that starts in one branch can hide directives; because every combination is parsed, one of the parses then differs, and the file is CG000. Text that only looks like a directive is therefore harmless and allowed.
- After every C# parse, the branches Roslyn took are compared with the ones `Conditional.fs` expects. A difference is CG000. This also covers a symbol that Roslyn might define by itself. It does not check the branches that are taken to be unreachable; the random tests do.
- Before parsing, C# text is refused when the characters `(`, `!`, `=`, `&` and `|` occur more than 2 000 times in one condition, or when `#if` and `#elif` are written more than 10 000 times: Roslyn recurses for each nested `#if` and takes quadratic time for `#elif`. This counts text in strings and comments too, as the depth cannot be read from the text.
- All parses of a file share one limit of 20 s. When it passes, the scanner's own loops are cancelled; a parser cannot be, and ends with the process. What the finished parses found is kept.
- When several parses see the same construct, one that is reported wins over one that is only counted (CG025 can be hollow in one combination only).
- Tests compare random C# and F# files with what is compiled for every set of symbols.
Consequences: a file with many independent `#if` symbols is an error until `allow` entries exist (M6): 8 that each have their own block are accepted, 9 are not. Deviation from plan: no.

## ADR-010 — Scanning F# with FCS (2026-12-19)
Context: spike T3.1 on FSharp.Compiler.Service 43.13.405. `FSharpChecker.ParseFile` parses `.fs`, `.fsi` and `.fsx` from text with `FSharpParsingOptions` alone (no project, no type checking, no `#r` resolution). Measured: with `Async.RunSynchronously` it runs on a pool thread, where 20 000 nested lambdas overflow the stack; started with `Async.StartImmediateAsTask` it stays on the calling thread, and no input up to 2 MB overflowed a 256 MB stack. Deeply nested brackets, type arguments and lambdas take quadratic time (2 000 levels about 1 s, 20 000 more than 15 s).
Decision:
- Parse and walk on the same large-stack thread with the same 20 s limit as C# (shared in `Scanning.fs`). No nesting limit before parsing: the time limit is enough. The walk uses an explicit stack and matches every node type of the pinned FCS without a catch-all, so an FCS upgrade that adds syntax breaks the build instead of leaving a gap.
- `IsExe = true` accepts files without a module declaration; `LangVersionText = "preview"`. One `FSharpChecker` per process, created on first use and called without its cache (the only static state).
- Parse errors: plan M3 asks for a note, ADR-008 makes unscanned files an error. A file with a syntax error and no `#if` is a note, because the compiler rejects it as well (checked against the real compiler: SDK 10.0.4xx also treats offside code as an error and no longer has `--strict-indentation-` or old language versions). With `#if`, a failed parse is an error: an escape hatch behind `#if RELEASE` could otherwise be hidden by garbage behind `#if FOO`. `COMPILED` (`INTERACTIVE` for scripts) is defined in the first parse and otherwise treated like any symbol: a script can be compiled in a project, and a source file loaded with `#load`. FCS adds `EDITING` and one of these two by itself, whatever the options say, so the scanner first renames the three symbols on directive lines (with a short suffix that occurs nowhere in the text, so the text stays about the same size); otherwise code behind `#if !EDITING` would be compiled but never seen.
- `#if`: FCS lists every directive with its parsed condition, also in inactive code. The file is parsed once for every combination of branches that can be compiled, with the limits and checks of ADR-011. All parses of a file, and the renaming above, share the 20 s limit.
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
Consequences: code that only an SDK before .NET 10 accepts (relaxed indentation) gets the note and is not scanned. Deviation from plan: yes (M3 acceptance: parse errors in files with `#if` are errors; §6.3: `nullArg` added to CG023, `UnboxGeneric` and `UnboxFast` to CG021).

## ADR-009 — Scanning hostile C# with Roslyn (2026-12-18)
Context: Roslyn 5.13.0 (`Microsoft.CodeAnalysis.CSharp`, named by plan 01 §3) overflows the stack on deeply nested brackets: its lookahead for tuple and generic types (`ScanType`) has no recursion guard, and a stack overflow ends the process. Its lexer takes quadratic time on nested interpolated strings, and its parser exponential time on some short inputs (`a ? [a ? [` …: it doubles per level, and 200 levels never end) without reacting to its cancellation token.
Decision: before parsing, count nesting on Roslyn's own tokens (so comments and strings cannot distort it) and refuse files with more than 2 000 open brackets (the C# compiler fails with CS8078 between 1 000 and 3 000), 10 000 brackets inside one interpolated string, 10 000 interpolated strings, or 200 interpolated strings inside one; parse on a background thread with a 256 MB stack and stop waiting after 20 s (.NET cannot stop the thread; it ends with the process), and scan no more files after 3 such timeouts in a run (the rest get CG000); walk the tree once with an explicit stack and do no work per occurrence that depends on tree depth. A refused file gets CG000. If a parser thread cannot be started, the run fails with exit 2. Lines are counted at '\n' only, like git, because Roslyn also ends lines at U+2028, U+0085 and a lone '\r'.
Consequences: code the compiler accepts is far below the limits. A file with `#if` was parsed twice, with none and with all of the tested symbols defined; ADR-011 replaces this. Deviation from plan: no.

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
