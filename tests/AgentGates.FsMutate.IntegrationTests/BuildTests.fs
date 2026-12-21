/// Builds of the fixture with all its mutants.
module AgentGates.FsMutate.IntegrationTests.BuildTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open AgentGates.FsMutate
open AgentGates.FsMutate.IntegrationTests.Fixture
open AgentGates.TestSupport.FixtureRepo

let private runIn copies cancel (repo: FixtureRepo) (args: string list) =
    use out = new StringWriter()
    use err = new StringWriter()

    let args =
        [ "--project"; "Calc/Calc.fsproj"; "--tests"; "Calc.Tests/Calc.Tests.fsproj" ]
        @ args

    let code =
        Cli.runIn { Directory = Ok copies } repo.Root cancel out err (Array.ofList args)

    let lines =
        out.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
        |> List.ofArray

    code, lines, err.ToString()

/// Calls `work` with a directory for the copies.
let private withCopies (work: string -> unit) =
    let copies = tempDirectory "fsmutate-copies"

    try
        work copies
    finally
        deleteTreeWithRetry copies

let private run repo args =
    let mutable result = 0, [], ""

    withCopies (fun copies ->
        result <- runIn copies CancellationToken.None repo args
        Expect.isEmpty (Directory.GetFileSystemEntries(Path.Combine(copies, "mutants"))) "the copy is gone")

    result

/// The place, mutator and status of each mutant in a JSON report.
let private statusesIn (lines: string list) =
    use report = JsonDocument.Parse(String.concat "\n" lines)

    [
        for file in report.RootElement.GetProperty("files").EnumerateObject() do
            for mutant in file.Value.GetProperty("mutants").EnumerateArray() do
                let start = mutant.GetProperty("location").GetProperty "start"
                let field (name: string) = mutant.GetProperty(name).GetString()
                $"""{file.Name}:{start.GetProperty "line"}:{start.GetProperty "column"} {field "mutatorName"}: {field "status"}"""
    ]

[<Tests>]
let tests =
    testSequenced
    <| testList
        "Build"
        [
            testCase "one that does not compile is left out, and without an active one the code does the same"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files

                withCopies (fun copies ->
                    let code, lines, err =
                        runIn
                            copies
                            CancellationToken.None
                            repo
                            [
                                "--tests"
                                "Calc.XunitTests/Calc.XunitTests.fsproj"
                                "--keep-temp"
                                "--format"
                                "json"
                                "--threshold"
                                "80"
                            ]

                    Expect.equal code 1 "the score is below 80 %"

                    let statuses = statusesIn lines
                    Expect.equal statuses.Length 20 "all of them"

                    Expect.equal
                        (statuses |> List.filter _.EndsWith("CompileError"))
                        [ "Calc/Rules.fs:28:28 arith: CompileError" ]
                        "only the subtraction of texts"

                    let copy =
                        Directory.GetDirectories(Path.Combine(copies, "mutants")) |> Array.exactlyOne

                    Expect.stringContains err $"the copy is {copy}" "said where it is"

                    let expecto = [ "exec"; "Calc.Tests/bin/Debug/net10.0/Calc.Tests.dll" ]
                    let xunit = [ "test"; "Calc.XunitTests"; "--no-build" ]

                    for tests in [ expecto; xunit ] do
                        let code, output = dotnet copy [] tests
                        Expect.equal code 0 output

                        // The first one, which is at the limit of an age that is tested.
                        let code, _ = dotnet copy [ "FSMUTATE_ACTIVE", "0" ] tests
                        Expect.notEqual code 0 "a test fails"

                    let reached (file: string) =
                        let code, output = dotnet copy [ "FSMUTATE_COVERAGE", file ] expecto
                        Expect.equal code 0 output

                        [
                            for file in Directory.GetFiles(Path.GetDirectoryName file, Path.GetFileName file + ".*") do
                                yield! File.ReadAllLines file |> Array.map int
                        ]
                        |> Set.ofList

                    // All but the one that does not compile, and the one in a function that no test calls.
                    let expected = set [ 0..19 ] - set [ 13; 18 ]

                    let directory = tempDirectory "fsmutate"

                    try
                        Expect.equal (reached (Path.Combine(directory, "reached"))) expected "what the tests reach"
                    finally
                        deleteTreeWithRetry directory

                    let other = tempDirectory "other"

                    try
                        Expect.equal
                            (reached (Path.Combine(other, "reached")))
                            Set.empty
                            "refused in other directories"
                    finally
                        deleteTreeWithRetry other

                    // The fixtures are in the directory for temporary files themselves.
                    let elsewhere = Path.Combine(AppContext.BaseDirectory, $"{Guid.NewGuid():N}")
                    Expect.equal (reached elsewhere) Set.empty "refused outside of the directory for temporary files")

                Expect.equal (repo.Git [ "status"; "--porcelain"; "--ignored" ]) "" "nothing new, also nothing ignored"
                Expect.equal (repo.Git [ "diff"; "HEAD" ]) "" "nothing changed"

            testCase "warnings that are errors, and an error outside of the mutant"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files

                repo.Write(
                    "Directory.Build.props",
                    "<Project><PropertyGroup><TargetFramework>net10.0</TargetFramework>"
                    + "<TreatWarningsAsErrors>true</TreatWarningsAsErrors></PropertyGroup></Project>"
                )

                repo.Write(
                    "Calc/Loops.fs",
                    // The type of the first value is too general with the mutant, which is an error at its name.
                    "module Calc.Loops\n\nlet nothing = Some []\nlet other = true\n\nlet countTo (n: int) = n + 0\n\nlet file (name: string) = name + \".exe\"\n"
                )

                let code, lines, err = run repo [ "--exclude"; "**/Rules.fs"; "--format"; "json" ]
                Expect.equal (code, err) (0, "") "it built"

                Expect.equal
                    (statusesIn lines)
                    [
                        "Calc/Loops.fs:3:15 option: CompileError"
                        "Calc/Loops.fs:4:13 bool: NoCoverage"
                        "Calc/Loops.fs:6:24 arith: Survived"
                        "Calc/Loops.fs:8:27 arith: CompileError"
                        // With the one around it, the compiler reports this one too.
                        "Calc/Loops.fs:8:34 string: NoCoverage"
                    ]
                    "only those that cause the errors"

            testCase "a project that does not build without mutants is an error of the tool"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files
                repo.Write("Calc/Loops.fs", "module Calc.Loops\n\nlet countTo (limit: int) : string = limit\n")
                let code, lines, err = run repo []
                Expect.equal (code, lines) (2, []) "no result"
                Expect.stringContains err "does not build without mutants: Loops.fs:3:37: FS0001: " "why"

            testCase "a run that is cancelled leaves nothing"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files

                withCopies (fun copies ->
                    use cancel = new CancellationTokenSource()

                    // As soon as the build writes something.
                    let isBuilding () =
                        Directory.GetFiles(copies, "*.dll", SearchOption.AllDirectories).Length > 0

                    let watcher =
                        async {
                            let mutable left = 600

                            while left > 0 && not (isBuilding ()) do
                                do! Async.Sleep 100
                                left <- left - 1

                            cancel.Cancel()
                            return left
                        }
                        |> Async.StartAsTask

                    Expect.throwsT<OperationCanceledException>
                        (fun () -> runIn copies cancel.Token repo [] |> ignore)
                        "cancelled"

                    Expect.isGreaterThan watcher.Result 0 "while it was building"

                    Expect.equal
                        (Directory.GetFileSystemEntries(Path.Combine(copies, "mutants")))
                        [||]
                        "the copy is gone")

                Expect.equal (repo.Git [ "status"; "--porcelain"; "--ignored" ]) "" "nothing new"
                Expect.equal (repo.Git [ "diff"; "HEAD" ]) "" "nothing changed"
        ]
