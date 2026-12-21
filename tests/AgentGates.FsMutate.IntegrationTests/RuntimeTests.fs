/// What fsmutate needs of the test runners (ADR-025): variables of the environment reach the code under test, a
/// program can write what it reached when it ends, and runs at the same time do not disturb each other.
module AgentGates.FsMutate.IntegrationTests.RuntimeTests

open System.IO
open System.Text.Json
open Expecto
open AgentGates.Core
open AgentGates.FsMutate
open AgentGates.FsMutate.IntegrationTests.Fixture

let private replace (file: string) (before: string) (after: string) =
    let text = File.ReadAllText file
    Expect.stringContains text before file
    File.WriteAllText(file, text.Replace(before, after))

/// The smallest thing with the same behaviour as a mutant.
let private control =
    """module Control

let private file = System.Environment.GetEnvironmentVariable "SPIKE_COVERAGE"

do
    if not (System.String.IsNullOrEmpty file) then
        System.AppDomain.CurrentDomain.ProcessExit.Add(fun _ -> System.IO.File.AppendAllText(file, "reached"))

let private active = System.Environment.GetEnvironmentVariable "SPIKE_ACTIVE" = "1"

// F# runs the `do` above only when a value of the file is used, as this one is.
let isActive () = active
"""

[<Tests>]
let tests =
    testSequenced
    <| testList
        "Test runners"
        [
            testCase "MSBuild gives the files of a project in their order, without a restore"
            <| fun () ->
                withCalc (fun directory ->
                    let code, output =
                        dotnet
                            directory
                            []
                            [
                                "msbuild"
                                "Calc/Calc.fsproj"
                                "-getItem:Compile"
                                "-getProperty:TargetFramework"
                            ]

                    Expect.equal code 0 output
                    use document = JsonDocument.Parse output
                    let compile = document.RootElement.GetProperty("Items").GetProperty "Compile"

                    Expect.equal
                        [
                            for item in compile.EnumerateArray() -> item.GetProperty("Identity").GetString()
                        ]
                        [ "Rules.fs"; "Loops.fs" ]
                        "files"

                    let properties = document.RootElement.GetProperty "Properties"
                    Expect.equal (properties.GetProperty("TargetFramework").GetString()) "net10.0" "framework")

            testCase "the fixture passes, and a switch in the environment works, with both runners"
            <| fun () ->
                withCalc (fun directory ->
                    let build project =
                        let code, output = dotnet directory [] [ "build"; project ]
                        Expect.equal code 0 output

                    let expecto = [ "exec"; "Calc.Tests/bin/Debug/net10.0/Calc.Tests.dll" ]

                    let runners =
                        [
                            expecto
                            [ "test"; "Calc.Tests"; "--no-build" ]
                            [ "test"; "Calc.XunitTests"; "--no-build" ]
                        ]

                    build "Calc.Tests"
                    build "Calc.XunitTests"

                    // Which runner a project gets, from what its packages say.
                    let isExpectoProgram project =
                        let copy = Paths.canonicalRoot directory

                        Expect.wantOk
                            (Projects.readTests copy (Path.Combine(copy, project)) |> Async.RunSynchronously)
                            project
                        |> _.IsExpectoProgram

                    Expect.isTrue (isExpectoProgram "Calc.Tests/Calc.Tests.fsproj") "a program of its own"
                    Expect.isFalse (isExpectoProgram "Calc.XunitTests/Calc.XunitTests.fsproj") "xUnit"

                    let project = Path.Combine(directory, "Calc.Tests", "Calc.Tests.fsproj")
                    let own = "<GenerateProgramFile>false</GenerateProgramFile>"
                    replace project own ""
                    Expect.isFalse (isExpectoProgram "Calc.Tests/Calc.Tests.fsproj") "one that runs no tests"
                    replace project "<IsTestProject>" (own + "<IsTestProject>")

                    for runner in runners do
                        let code, output = dotnet directory [] runner
                        Expect.equal code 0 output

                    File.WriteAllText(Path.Combine(directory, "Calc", "Control.fs"), control)

                    replace
                        (Path.Combine(directory, "Calc", "Calc.fsproj"))
                        "<Compile Include=\"Rules.fs\" />"
                        "<Compile Include=\"Control.fs\" /><Compile Include=\"Rules.fs\" />"

                    replace
                        (Path.Combine(directory, "Calc", "Rules.fs"))
                        "age >= 18"
                        "(if Control.isActive () then (age > 18) else (age >= 18))"

                    build "Calc.Tests"
                    build "Calc.XunitTests"

                    for i, runner in List.indexed runners do
                        let file = Path.Combine(directory, $"coverage-{i}")
                        let code, output = dotnet directory [ "SPIKE_COVERAGE", file ] runner
                        Expect.equal code 0 output
                        Expect.equal (File.ReadAllText file) "reached" "written when the program ended"

                        // At the same time, on the same files.
                        let codes =
                            [ "0"; "1"; "0"; "1" ]
                            |> List.map (fun active ->
                                async { return dotnet directory [ "SPIKE_ACTIVE", active ] runner |> fst })
                            |> Async.Parallel
                            |> Async.RunSynchronously

                        Expect.equal codes [| 0; 1; 0; 1 |] $"{runner}")
        ]
