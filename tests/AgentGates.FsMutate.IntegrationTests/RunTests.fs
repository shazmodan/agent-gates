/// Whole runs on the fixture. Its README says why each mutant has its status.
module AgentGates.FsMutate.IntegrationTests.RunTests

open System
open System.Collections.Concurrent
open System.IO
open System.Text.Json
open Expecto
open AgentGates.Core
open AgentGates.FsMutate
open AgentGates.FsMutate.Model
open AgentGates.FsMutate.IntegrationTests.Fixture
open AgentGates.TestSupport.FixtureRepo

let private expected =
    let file = Path.Combine(AppContext.BaseDirectory, "expected-statuses.json")

    JsonSerializer.Deserialize<Map<string, string>>(File.ReadAllText file)

let private expecto = "Calc.Tests/Calc.Tests.fsproj"
let private xunit = "Calc.XunitTests/Calc.XunitTests.fsproj"

/// The command lines of programs that use a directory. Only on Linux; on Windows it could not be removed.
let private programsIn (directory: string) =
    if OperatingSystem.IsLinux() then
        [
            for id in Directory.GetDirectories "/proc" do
                let text =
                    try
                        File.ReadAllText(Path.Combine(id, "cmdline"))
                    with _ ->
                        ""

                if text.Contains directory then
                    text
        ]
    else
        []

/// The result, the ids of the mutants whose tests ran, and what was reported.
let private run (repo: FixtureRepo) tests kind concurrency =
    let copies = tempDirectory "fsmutate-copies"
    let started = ConcurrentBag<int>()
    let warnings = ConcurrentBag<string>()

    let options: Analysis.Options =
        {
            Project = "Calc/Calc.fsproj"
            Tests = tests
            Mutators = Mutators.all |> List.filter _.IsDefault
            Exclude = Globs.create []
            Since = None
            Run =
                Some
                    {
                        Kind = kind
                        Concurrency = concurrency
                        TimeoutFactor = 3.0
                    }
            Copies = copies
            Keep = false
        }

    let events: Analysis.Events =
        {
            Warn = warnings.Add
            Started = fun mutant -> started.Add mutant.Id
        }

    try
        let result = Analysis.run options events (repo.Open()) |> Async.RunSynchronously

        Expect.isEmpty (programsIn copies) "no program is left"
        Expect.isEmpty (Directory.GetFileSystemEntries(Path.Combine(copies, "mutants"))) "the copy is gone"
        result, List.sort (List.ofSeq started), List.ofSeq warnings
    finally
        deleteTreeWithRetry copies

let private isAsExpectedWith
    (said: string list)
    (result: Result<Analysis.Outcome, string>, started: int list, warnings: string list)
    =
    let mutants = (Expect.wantOk result "it ran").Mutants

    let statuses =
        mutants
        |> List.map (fun m -> $"{m.File}:{m.Span.Line}:{m.Span.Column + 1} {m.Mutator}", string m.Status)
        |> Map.ofList

    Expect.equal statuses expected "statuses"

    let withTests =
        mutants
        |> List.filter (fun m -> m.Status <> NoCoverage && m.Status <> CompileError)
        |> List.map _.Id
        |> List.sort

    Expect.equal started withTests "each that the tests reach ran once, and no other"
    Expect.equal warnings said "what was reported"

let private isAsExpected = isAsExpectedWith []

[<Tests>]
let tests =
    testSequenced
    <| testList
        "Run"
        [
            testCase "an Expecto program, four at the same time"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files
                run repo [ expecto ] Runner.Auto 4 |> isAsExpected
                Expect.equal (repo.Git [ "status"; "--porcelain"; "--ignored" ]) "" "nothing new"

            testCase "an Expecto program, one after another"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files
                run repo [ expecto ] Runner.Exe 1 |> isAsExpected

            testCase "dotnet test with xUnit, four at the same time"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files
                run repo [ xunit ] Runner.Auto 4 |> isAsExpected

            testCase "dotnet test with Expecto, and a second project whose tests reach nothing"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files

                repo.Write("Other/Other.fsproj", Map.find xunit (Map.ofList files))

                repo.Write(
                    "Other/Tests.fs",
                    "module Other\n\nopen Xunit\n\n[<Fact>]\nlet nothing () = Assert.True true\n"
                )

                run repo [ expecto; "Other/Other.fsproj" ] Runner.DotnetTest 4
                |> isAsExpectedWith [ "the tests of Other.fsproj reach none of the mutants" ]

            testCase "tests that do not pass without a mutant are an error of the tool"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files

                let rules = Map.find "Calc/Rules.fs" (Map.ofList files)
                repo.Write("Calc/Rules.fs", rules.Replace("age >= 18", "age >= 21"))

                let result, started, _ = run repo [ expecto ] Runner.Auto 4
                let reason = Expect.wantError result "no result"
                Expect.stringContains reason "the tests of Calc.Tests.fsproj do not pass without a mutant" "which"
                Expect.stringContains reason "at the limit" "what the tests said"
                Expect.equal started [] "no mutant"
        ]
