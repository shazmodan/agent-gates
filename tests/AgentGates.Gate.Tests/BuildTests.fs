/// The build step with real builds.
module AgentGates.Gate.Tests.BuildTests

open System
open System.IO
open Expecto
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Gate
open AgentGates.Gate.Config
open AgentGates.Gate.Step
open AgentGates.TestSupport.FixtureRepo

let private step: Step =
    {
        Id = "build"
        Work = Builtin Build
        Args = []
        Modes = set [ Fast ]
        DependsOn = []
        Timeout = TimeSpan.FromMinutes 5.0
        Threshold = None
    }

let private build (repo: FixtureRepo) solution =
    BuildStep.run repo.Root solution step |> Async.RunSynchronously

let private framework = $"net{Environment.Version.Major}.0"

let private project properties items =
    $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup>{properties}</PropertyGroup><ItemGroup>{items}</ItemGroup></Project>"

let private csharp =
    project
        $"<TargetFrameworks>{framework};netstandard2.0</TargetFrameworks><LangVersion>latest</LangVersion><Nullable>enable</Nullable>"
        ""

let private warning =
    "public static class A\n{\n    public static int F(string? s) => s.Length;\n}\n"

let private summary (result: StepResult) =
    result.Findings
    |> List.map (fun f -> f.RuleId, f.Severity, f.Location |> Option.map (fun l -> l.Path, l.StartLine, l.StartColumn))

[<Tests>]
let tests =
    testList
        "Build step"
        [
            testCase "a warning in C# is found once, also when nothing changed since the last build"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "src/Cs.csproj", csharp; "src/A.cs", warning ]

                for run in [ "first"; "second" ] do
                    let result = build repo (Some "src/Cs.csproj")
                    Expect.equal result.Outcome Finished run

                    Expect.equal (summary result) [ "CS8602", Severity.Warning, Some("src/A.cs", 3, 39) ] run

                    Expect.isEmpty (Directory.GetFiles(repo.FullPath ".gate/run/build")) "the log is gone"

            testCase "a warning in F#"
            <| fun () ->
                let fsharp =
                    project $"<TargetFramework>{framework}</TargetFramework>" "<Compile Include=\"B.fs\" />"

                use repo =
                    FixtureRepo.CreateFrom
                        [
                            "src/Fs.fsproj", fsharp
                            "src/B.fs", "module B\n\nlet f x =\n    match x with\n    | Some y -> y\n"
                        ]

                let result = build repo (Some "src/Fs.fsproj")
                Expect.equal result.Outcome Finished "outcome"
                Expect.equal (summary result) [ "FS0025", Severity.Warning, Some("src/B.fs", 4, 11) ] "findings"

            testCase "errors fail the step, and it shows where they are"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom [ "Cs.csproj", csharp; "src/A.cs", "public class A : Missing { }\n" ]

                let result = build repo None

                match result.Outcome with
                | Failed(reason, output) ->
                    Expect.stringContains reason "1 errors" "reason"
                    Expect.equal output.Length 1 "one error"
                    Expect.stringStarts output[0] "src/A.cs:1:18: CS0246: " "place"
                | other -> failtest $"{other}"

            testCase "a build without an error in its log shows its output"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "README.md", "nothing to build" ]

                match (build repo None).Outcome with
                | Failed(reason, output) ->
                    Expect.stringStarts reason "GATE001" "reason"
                    Expect.exists output (fun line -> line.Contains "MSB1003") "output"
                | other -> failtest $"{other}"

            testCase "a log that was cut off is an error"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom
                        [
                            "a.proj",
                            "<Project><Target Name=\"T\"><Warning Code=\"W1\" Text=\"text\" /></Target></Project>"
                        ]

                let log = repo.FullPath "a.binlog"

                let spec =
                    Process.spec
                        "dotnet"
                        [ "msbuild"; "a.proj"; "-nologo"; "-nodeReuse:false"; "-bl:a.binlog" ]
                        repo.Root

                let result = Process.run spec |> Async.RunSynchronously
                Expect.isOk result "the build"
                let found = Expect.wantOk (BuildStep.readLog log) "the whole log"
                Expect.equal (found |> List.map _.Code) [ "W1" ] "the warning"
                let bytes = File.ReadAllBytes log

                for part in [ 2; 4; 10 ] do
                    File.WriteAllBytes(log, bytes[.. bytes.Length * (part - 1) / part])
                    Expect.isError (BuildStep.readLog log) $"without 1/{part}"

            testCase "a log of another build is an error"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom [ "a.proj", "<Project><Target Name=\"T\" /></Project>" ]

                let spec =
                    Process.spec
                        "dotnet"
                        [ "msbuild"; "a.proj"; "-nologo"; "-nodeReuse:false"; "-bl:a.binlog" ]
                        repo.Root

                Expect.isOk (Process.run spec |> Async.RunSynchronously) "the build"
                Expect.isOk (BuildStep.readLog (repo.FullPath "a.binlog")) "its own log"
                File.Move(repo.FullPath "a.binlog", repo.FullPath "b.binlog")

                let reason =
                    Expect.wantError (BuildStep.readLog (repo.FullPath "b.binlog")) "another one"

                Expect.stringContains reason "not of this build" "why"

            testCase "a file that is no log is an error"
            <| fun () ->
                let file = Path.GetTempFileName()

                try
                    File.WriteAllText(file, "not a log")
                    Expect.isError (BuildStep.readLog file) "refused"
                finally
                    File.Delete file

            testCase "a path that starts at the project"
            <| fun () ->
                let diagnostic: BuildStep.Diagnostic =
                    {
                        Severity = Severity.Warning
                        Code = ""
                        File = "x/A.resx"
                        Line = 0
                        Column = 0
                        Project = Path.Combine(Path.GetTempPath(), "p", "P.csproj")
                        Message = "m"
                    }

                let found =
                    BuildStep.toFindings [ diagnostic; diagnostic; { diagnostic with File = "" } ]

                Expect.equal
                    (found
                     |> List.map (fun f -> f.RuleId, f.Location |> Option.map (fun l -> Path.GetFullPath l.Path)))
                    [
                        "MSBUILD", Some(Path.GetFullPath(Path.Combine(Path.GetTempPath(), "p", "x", "A.resx")))
                        "MSBUILD", Some diagnostic.Project
                    ]
                    "places"
        ]
