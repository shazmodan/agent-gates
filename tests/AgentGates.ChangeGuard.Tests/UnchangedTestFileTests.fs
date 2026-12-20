/// The parts of CG030 that need a repository: unchanged files, and project files.
module AgentGates.ChangeGuard.Tests.UnchangedTestFileTests

open System
open Expecto
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.ChangeGuard
open AgentGates.ChangeGuard.Tests.RuleMatrix
open AgentGates.TestSupport.FixtureRepo

/// A C# test class with one test per name and body.
let private tests (items: (string * string) list) =
    let methods =
        items |> List.map (fun (name, body) -> $"[Fact] void {name}() {{ {body} }}\n")

    "class C\n{\n" + String.Join("", methods) + "}\n"

let private a = "Assert.True(x);"

let private summary (findings: Finding list) =
    findings
    |> List.map (fun f -> f.RuleId, f.Location |> Option.map (fun l -> l.Path), f.Message)

/// `analyze` of the working tree with other limits for the search.
let private analyzeWith limits (repo: FixtureRepo) =
    match
        Collect.runWith limits Settings.defaults Rules.scannerFor (repo.Open()) "main" None
        |> Async.RunSynchronously
    with
    | Ok changes -> Rules.evaluate changes
    | Error e -> failtestf "collect failed: %s" (Collect.describe e)

[<Tests>]
let unchangedTests =
    testList
        "Unchanged test files"
        [
            testCase "a test moved to an unchanged file is not CG030, but one that only has its name is"
            <| fun () ->
                use repo = FixtureRepo.Create()
                repo.Write("tests/Old/A.cs", tests [ "Moved", a; "Different", a; "Decoy", a; "Skipped", a; "Stays", a ])
                repo.Write("tests/New/A.cs", tests [ "Moved", a; "Different", a + a ])
                repo.Write("src/A.cs", tests [ "Decoy", a ])
                repo.Write("tests/New/B.cs", "[Ignore] " + tests [ "Skipped", a ])

                // Enough files with the name that the class is searched for too.
                for i in 1..60 do
                    repo.Write($"tests/Many/F{i}.cs", "// Moved\n")

                repo.Commit "base" |> ignore
                repo.Git [ "switch"; "-q"; "-c"; "work" ] |> ignore
                repo.Write("tests/Old/A.cs", tests [ "Stays", a ])

                let expected =
                    [
                        for name in [ "Different"; "Decoy"; "Skipped" ] ->
                            "CG030", Some "tests/Old/A.cs", $"test removed: C.{name}"
                    ]

                Expect.equal (summary (analyze repo None)) expected "working tree"
                let sha = repo.Commit "work"
                repo.Write("tests/New/A.cs", tests [])
                Expect.equal (summary (analyze repo (Some sha))) expected "commit"

            testCase "an unchanged test file that cannot be scanned matters only for a removed test"
            <| fun () ->
                use repo = FixtureRepo.Create()
                repo.Write("tests/A.cs", tests [ "Gone", a; "Stays", a ])
                repo.Write("tests/Broken.fs", "let Gone = (\n")
                repo.Commit "base" |> ignore
                repo.Write("tests/A.cs", tests [ "Gone", a; "Stays", a + a ])
                Expect.isEmpty (analyze repo None) "nothing was removed"
                repo.Write("tests/A.cs", tests [ "Stays", a ])
                let f = analyze repo None |> List.exactlyOne
                Expect.equal (f.RuleId, f.Severity) ("CG030", Severity.Error) "only the removed test"
                Expect.stringContains f.Message "tests/Broken.fs: could not parse" "says what was not searched"

            testCase "more removed tests than are searched for are all reported"
            <| fun () ->
                use repo = FixtureRepo.Create()
                let many = [ for i in 1..500 -> $"Test{i}", a ] @ [ "Last", a ]
                repo.Write("tests/A.cs", tests many)
                repo.Write("tests/Copy/A.cs", tests (List.take 500 many))
                repo.Write("tests/Copy/B.cs", tests (List.skip 500 many))
                repo.Commit "base" |> ignore
                repo.Write("tests/A.cs", tests [])
                let f = analyze repo None |> List.exactlyOne
                Expect.stringContains f.Message "C.Last" "the one that was not searched for"
                Expect.stringContains f.Message "too many names" "says why"

            testCase "the directory of a *Tests.fsproj holds tests, also when the project is renamed"
            <| fun () ->
                use repo = FixtureRepo.Create()

                let project =
                    "<Project Sdk=\"Microsoft.NET.Sdk\"><!-- some text to find the rename by --></Project>\n"

                repo.Write("src/UnitTests/UnitTests.fsproj", project)
                repo.Write("src/UnitTests/A.cs", tests [ "Gone", a ])
                repo.Commit "base" |> ignore
                repo.Write("src/UnitTests/A.cs", tests [])
                let expected = [ "CG030", Some "src/UnitTests/A.cs", "test removed: C.Gone" ]
                Expect.equal (summary (analyze repo None)) expected "unchanged project"

                repo.Git [ "mv"; "src/UnitTests/UnitTests.fsproj"; "src/UnitTests/Units.fsproj" ]
                |> ignore

                Expect.equal (summary (analyze repo None)) expected "renamed project"

            testCase "a test file that moves away from every project is reported, however git sees the move"
            <| fun () ->
                use repo = FixtureRepo.Create()
                let source = tests [ "A", a; "B", a ]
                repo.Write("tests/Auth.Tests/Auth.Tests.csproj", "<Project />\n")
                repo.Write("tests/Auth.Tests/T.cs", source)
                repo.Commit "base" |> ignore
                repo.Git [ "switch"; "-q"; "-c"; "work" ] |> ignore

                let ids head =
                    analyze repo head |> List.map (fun f -> f.RuleId) |> List.sort

                let expected = [ "CG030"; "CG030"; "CG034" ]

                repo.Delete "tests/Auth.Tests/T.cs"
                repo.Write("tests/Archive/T.cs", source)
                Expect.equal (ids None) expected "deleted and untracked"
                repo.Git [ "add"; "-A" ] |> ignore
                Expect.equal (ids None) expected "renamed in the index"
                let sha = repo.Commit "work"
                Expect.equal (ids (Some sha)) expected "committed"

                // The project list is that of the head, not of the working tree.
                repo.Write("tests/Archive/Archive.csproj", "<Project Sdk=\"Microsoft.NET.Sdk\" />\n")
                Expect.equal (ids (Some sha)) expected "still not in the commit"
                let f = analyze repo None |> List.exactlyOne
                Expect.equal (f.RuleId, f.Severity) ("CG030", Severity.Warning) "an untracked project compiles it"
                Expect.stringContains f.Message "a project which is new" "but it is new"

            testCase "a copy in an unchanged file only counts when a project can compile it"
            <| fun () ->
                use repo = FixtureRepo.Create()
                repo.Write("tests/Auth.Tests/Auth.Tests.csproj", "<Project />\n")
                repo.Write("tests/Auth.Tests/T.cs", tests [ "InArchive", a; "InProject", a; "Stays", a ])
                repo.Write("tests/Archive/T.cs", tests [ "InArchive", a ])
                repo.Write("tests/Other/Other.csproj", "<Project />\n")
                repo.Write("tests/Other/T.cs", tests [ "InProject", a ])
                repo.Commit "base" |> ignore
                repo.Write("tests/Auth.Tests/T.cs", tests [ "Stays", a ])

                Expect.equal
                    (summary (analyze repo None))
                    [ "CG030", Some "tests/Auth.Tests/T.cs", "test removed: C.InArchive" ]
                    "only the one without a project"

            testCase "a removed test is reported with the reason when a limit of the search is reached"
            <| fun () ->
                use repo = FixtureRepo.Create()
                repo.Write("tests/A.cs", tests [ "Gone1", a; "Gone2", a; "Stays", a ])
                repo.Write("tests/Copy/A.cs", tests [ "Gone1", a ])
                repo.Write("tests/Copy/B.cs", tests [ "Gone2", a ])
                repo.Commit "base" |> ignore
                repo.Write("tests/A.cs", tests [ "Stays", a ])
                let limits = Collect.defaultLimits
                Expect.equal (limits.Files, limits.Texts) (5_000, 500) "the documented limits"
                Expect.equal limits.Time (TimeSpan.FromSeconds 60.0) "the documented time"

                let gone1, gone2 = "C.Gone1", "C.Gone2"

                for name, limits, expected, reason in
                    [
                        "default", limits, [], ""
                        "files", { limits with Files = 1 }, [ gone2 ], "more than 1 files"
                        "time", { limits with Time = TimeSpan.Zero }, [ gone1; gone2 ], "it took too long"
                        "names", { limits with Texts = 1 }, [ gone2 ], "too many names"
                        // These two only change how the search is done.
                        "names per command", { limits with TextsPerCommand = 1 }, [], ""
                        "many files", { limits with ManyFiles = 0 }, [], ""
                    ] do
                    let found = analyzeWith limits repo
                    Expect.equal (found |> List.map (fun f -> f.Properties["enclosingSymbol"])) expected name

                    for f in found do
                        Expect.equal (f.RuleId, f.Severity) ("CG030", Severity.Error) name
                        Expect.stringContains f.Message reason name

            testCase "the longest command that a search can need fits in a command line"
            <| fun () ->
                use repo = FixtureRepo.Create()

                let limits =
                    { Collect.defaultLimits with
                        ManyFiles = 0
                    }

                let long = String('x', 400)

                // Names with spaces are quoted. Each module is searched for as well.
                let file path first last names =
                    let modules =
                        [
                            for i in first..last do
                                $"module M{i:D3}{long.Substring(0, 196)} ="

                                if List.contains i names then
                                    $"    [<Fact>]\n    let ``{i:D3} {long}`` () = Assert.True true"
                                else
                                    "    let x = 1"
                        ]

                    repo.Write(path, "namespace N\n" + String.Join("\n", modules) + "\n")

                let all = [ 1 .. limits.TextsPerCommand ]
                file "tests/A.fs" 1 all.Length all
                file "tests/Copy.fs" 1 all.Length all
                repo.Commit "base" |> ignore
                file "tests/A.fs" 1 all.Length []
                Expect.equal (summary (analyzeWith limits repo)) [] "every copy is found"

            testCase "a path that is too deep is an error, or not searched"
            <| fun () ->
                use repo = FixtureRepo.Create()
                let deep = String.replicate Globs.maxDepth "a/" + "My.Tests/"
                repo.Write("tests/A.cs", tests [ "Gone", a ])
                repo.Write("Copy.cs", tests [ "Gone", a ])

                // Through the index, because not every system can write such a path.
                let add path =
                    let blob = (repo.Git [ "hash-object"; "-w"; "Copy.cs" ]).Trim()

                    repo.Git [ "update-index"; "--add"; "--cacheinfo"; $"100644,{blob},{path}" ]
                    |> ignore

                let commit (message: string) =
                    repo.Git [ "commit"; "-q"; "-m"; message ] |> ignore
                    (repo.Git [ "rev-parse"; "HEAD" ]).Trim()

                repo.Git [ "add"; "." ] |> ignore
                add (deep + "Copy.cs")
                commit "base" |> ignore
                repo.Git [ "switch"; "-q"; "-c"; "work" ] |> ignore
                repo.Write("tests/A.cs", tests [])
                repo.Git [ "add"; "tests/A.cs" ] |> ignore
                let removed = commit "removed"
                let f = analyze repo (Some removed) |> List.exactlyOne
                Expect.equal f.RuleId "CG030" "the copy does not count"
                Expect.stringContains f.Message "path is too long" "says why"
                Expect.stringContains f.Message "/My.Tests/Copy.cs" "names it"

                for path, shown in
                    [
                        deep + "Ne\u202ew.cs", "/My.Tests/New.cs"
                        deep + "New.csproj", "/My.Tests/New.csproj"
                    ] do
                    add path
                    let sha = commit "deep"

                    match
                        Collect.run Settings.defaults Rules.scannerFor (repo.Open()) "main" (Some sha)
                        |> Async.RunSynchronously
                    with
                    | Error(Collect.PathTooDeep found as e) ->
                        Expect.stringStarts found deep "the path"
                        Expect.isLessThan (Collect.describe e).Length 300 "a short message"
                        Expect.stringEnds (Collect.describe e) shown "names the path, safe to print"
                    | other -> failtestf "expected an error, got %A" other
        ]
