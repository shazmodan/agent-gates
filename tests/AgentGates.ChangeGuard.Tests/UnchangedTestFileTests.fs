/// The parts of CG030 that need a repository: unchanged files, and project files.
module AgentGates.ChangeGuard.Tests.UnchangedTestFileTests

open System
open Expecto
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
        ]
