/// The test and coverage steps with real tests. The packages are those of this project, so that nothing is loaded.
module AgentGates.Gate.Tests.TestStepTests

open System
open System.IO
open System.Text.Json
open System.Threading
open Expecto
open AgentGates.Gate
open AgentGates.TestSupport.FixtureRepo

let private framework = $"net{Environment.Version.Major}.0"

let private packages =
    lazy
        (use stream =
            Reflection.Assembly.GetExecutingAssembly().GetManifestResourceStream "Directory.Packages.props"

         use reader = new StreamReader(stream)
         reader.ReadToEnd())

let private props =
    $"<Project><PropertyGroup><TargetFramework>{framework}</TargetFramework><NuGetAudit>false</NuGetAudit>"
    + "<DisableImplicitFSharpCoreReference>true</DisableImplicitFSharpCoreReference></PropertyGroup>"
    + "<ItemGroup><PackageReference Include=\"FSharp.Core\" /></ItemGroup></Project>"

let private library =
    "<Project Sdk=\"Microsoft.NET.Sdk\"><ItemGroup><Compile Include=\"A.fs\" /></ItemGroup></Project>"

let private testProject =
    "<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><OutputType>Exe</OutputType><GenerateProgramFile>false</GenerateProgramFile></PropertyGroup>"
    + "<ItemGroup><Compile Include=\"T.fs\" /><ProjectReference Include=\"../lib/lib.fsproj\" />"
    + "<PackageReference Include=\"coverlet.collector\" /><PackageReference Include=\"Expecto\" />"
    + "<PackageReference Include=\"YoloDev.Expecto.TestSdk\" /><PackageReference Include=\"Microsoft.NET.Test.Sdk\" /></ItemGroup></Project>"

let private testsWith (cases: string) =
    "module T\n\nopen Expecto\n\n[<Tests>]\nlet tests =\n    testList \"L\" [\n"
    + cases
    + "    ]\n\n[<EntryPoint>]\nlet main argv = runTestsInAssemblyWithCLIArgs [] argv\n"

let private passing =
    "        testCase \"good\" <| fun () -> Expect.equal (A.f 1) 1 \"one\"\n"

let private failing =
    "        testCase \"bad\" <| fun () -> Expect.equal (A.f 1) 5 \"should be five\"\n"

let private config =
    "{ \"solution\": \"t/t.fsproj\", \"steps\": [ "
    + "{ \"id\": \"build\", \"builtin\": \"build\" }, "
    + "{ \"id\": \"test\", \"builtin\": \"test\", \"dependsOn\": [\"build\"] }, "
    + "{ \"id\": \"cover\", \"builtin\": \"diff-coverage\", \"dependsOn\": [\"test\"], \"threshold\": 80 } ] }"

let private fixture () =
    FixtureRepo.CreateFrom
        [
            "Directory.Packages.props", packages.Value
            "Directory.Build.props", props
            ".gitignore", "bin/\nobj/\n"
            "gate.json", config
            "lib/lib.fsproj", library
            "lib/A.fs", "module A\n\nlet f x = x\n"
            "t/t.fsproj", testProject
            "t/T.fs", testsWith passing
        ]

/// The report of a run for uncommitted changes.
let private gate (repo: FixtureRepo) args =
    use out = new StringWriter()
    use err = new StringWriter()

    let args = [ "--since"; "HEAD"; "--format"; "agent"; "--no-baseline" ] @ args

    let code = Cli.runIn repo.Root CancellationToken.None out err (Array.ofList args)
    Expect.equal (err.ToString()) "" "no tool error"
    code, JsonDocument.Parse(out.ToString()).RootElement

let private items (report: JsonElement) (name: string) (properties: string list) =
    [
        for item in report.GetProperty(name).EnumerateArray() ->
            properties
            |> List.map (fun property ->
                match item.TryGetProperty property with
                | true, value -> value.ToString()
                | _ -> "")
    ]

[<Tests>]
let tests =
    // One after another: each of them builds.
    testSequenced
    <| testList
        "Test step"
        [
            testCase "a report that names too many other directories is an error, not one without the changed file"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "src/A.cs", "a" ]

                let write decoys =
                    let classes =
                        [
                            for i in 1..decoys do
                                $"/x{i}/a/b/c/d/e/f/g/h/i/j/k/l/m/n/o/p/q/r/s/t/u/v/w/x/y/z/B.cs"

                            repo.FullPath "src/A.cs"
                        ]
                        |> List.map (fun file ->
                            $"<class filename=\"{file}\"><lines><line number=\"1\" hits=\"0\" /></lines></class>")
                        |> String.concat ""

                    repo.Write(".gate/run/test/a/coverage.cobertura.xml", $"<coverage>{classes}</coverage>")
                    let results = TestStep.readResults repo.Root "test" (fun _ -> true)
                    (Expect.wantOk results "the results").Coverage

                Expect.equal (write 1) (Ok(Map [ "src/A.cs", Map [ 1, false ] ])) "found"
                Expect.stringContains (Expect.wantError (write 5000) "refused") "takes too long" "why"

            testCase "a test that fails and lines that no test runs"
            <| fun () ->
                use repo = fixture ()
                let code, report = gate repo []
                Expect.equal code 0 (report.ToString())

                repo.Write(
                    "lib/A.fs",
                    "module A\n\nlet f x = x\n\n// A comment.\nlet g x =\n    printfn \"g\"\n    x + 1\n"
                )

                repo.Write("t/T.fs", testsWith (passing + failing))
                let code, report = gate repo []
                Expect.equal code 1 (report.ToString())

                match items report "regressions" [ "step"; "rule"; "file"; "line"; "message" ] with
                | [ [ "cover"; "GATE030"; ""; ""; coverage ]; [ "test"; "GATE020"; "t/T.fs"; "9"; message ] ] ->
                    Expect.stringContains coverage "0.0 % of the changed lines (0 of 2)" "share"
                    Expect.stringEnds coverage "not run: lib/A.fs: 7-8" "lines"
                    Expect.equal message "L.bad: should be five. expected: 5 actual: 1" "test"
                | other -> failtest $"{other} in {report}"

                Expect.isEmpty (Directory.GetFileSystemEntries(repo.FullPath ".gate/run/test")) "the results are gone"

                // The tests are built again, because this run has no build step.
                repo.Write("t/T.fs", testsWith passing)
                let code, report = gate repo [ "--only"; "test" ]
                Expect.equal code 0 (report.ToString())

                let code, report = gate repo [ "--only"; "cover" ]
                Expect.equal code 1 "an old report is not used"
                Expect.stringContains (items report "failedSteps" [ "reason" ]).Head.Head "in the same run" "why"

            testCase "no tests, and tests that end the program"
            <| fun () ->
                use repo = fixture ()
                repo.Write("t/T.fs", testsWith "")
                let code, report = gate repo [ "--only"; "test" ]
                Expect.equal code 1 "nothing was tested"
                Expect.stringContains (items report "failedSteps" [ "reason" ]).Head.Head "no test was run" "why"

                repo.Write(
                    "t/T.fs",
                    testsWith "        testCase \"end\" <| fun () -> System.Environment.FailFast \"bye\"\n"
                )

                let code, report = gate repo [ "--only"; "test" ]
                Expect.equal code 1 "the tests did not end"
                Expect.stringContains (items report "failedSteps" [ "reason" ]).Head.Head "exit code 1" "why"

            testCase "a test platform that is not supported, and tests that do not build"
            <| fun () ->
                use repo = fixture ()
                repo.Write("t/T.fs", "module T\n\nlet x: int = \"\"\n")
                let code, report = gate repo [ "--only"; "test" ]
                Expect.equal code 1 "it does not build"
                Expect.stringContains (items report "failedSteps" [ "output" ]).Head.Head "FS0001" "the error"

                repo.Write("global.json", "{ \"test\": { \"runner\": \"Microsoft.Testing.Platform\" } }")
                let code, report = gate repo [ "--only"; "test" ]
                Expect.equal code 1 "not supported"

                Expect.stringContains
                    (items report "failedSteps" [ "reason" ]).Head.Head
                    "not supported yet"
                    "the platform"
        ]
