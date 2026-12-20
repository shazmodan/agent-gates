/// The format step with the real formatters.
module AgentGates.Gate.Tests.FormatTests

open System
open System.IO
open Expecto
open AgentGates.Core
open AgentGates.Gate
open AgentGates.Gate.Config
open AgentGates.Gate.Step
open AgentGates.TestSupport.FixtureRepo

let private step: Step =
    {
        Id = "format"
        Work = Builtin Format
        Args = []
        Modes = set [ Fast ]
        DependsOn = []
        Timeout = TimeSpan.FromMinutes 5.0
        Threshold = None
    }

let private format (repo: FixtureRepo) =
    async {
        let! opened = Git.openRepo repo.Root
        return! FormatStep.run (Expect.wantOk opened "the repository") (Some "cs/Cs.csproj") step
    }
    |> Async.RunSynchronously

let private csproj =
    $"<Project Sdk=\"Microsoft.NET.Sdk\"><PropertyGroup><TargetFramework>net{Environment.Version.Major}.0</TargetFramework></PropertyGroup></Project>"

/// A file at the top of this repository, whose tools are restored before the tests.
let private ofThisRepository name =
    let rec find (directory: string) =
        let file = Path.Combine(directory, name)

        if File.Exists file then
            File.ReadAllText file
        else
            find (Path.GetDirectoryName directory)

    find AppContext.BaseDirectory

let private both (csharp: string) (fsharp: string) =
    FixtureRepo.CreateFrom
        [
            ".config/dotnet-tools.json", ofThisRepository "dotnet-tools.json"
            // Tools are restored for one SDK, and another one does not find them.
            "global.json", ofThisRepository "global.json"
            ".gitignore", "obj/\nbin/\nignored/\n"
            ".editorconfig", "root = true\n"
            "cs/Cs.csproj", csproj
            "cs/src/A.cs", csharp.ReplaceLineEndings()
            "fs/B.fs", fsharp
        ]

let private goodCSharp = "public class A\n{\n    public int F() { return 1; }\n}\n"
let private goodFSharp = "module B\n\nlet f x = x\n"

let private places (result: StepResult) =
    result.Findings
    |> List.map (fun f -> f.RuleId, f.Location |> Option.map (fun l -> l.Path, l.StartLine))

[<Tests>]
let tests =
    testList
        "Format step"
        [
            testCase "files of both languages that are not formatted"
            <| fun () ->
                use repo =
                    both (goodCSharp.Replace("int F", "int    F")) "module B\n\nlet   f x =   x\n"

                repo.Write("ignored/C.fs", "module C\nlet   (((\n")
                let result = format repo
                Expect.equal result.Outcome Finished "outcome"

                Expect.equal
                    (places result)
                    [ "GATE010", Some("cs/src/A.cs", 0); "GATE010", Some("fs/B.fs", 0) ]
                    "findings"

            testCase "formatted files"
            <| fun () ->
                use repo = both goodCSharp goodFSharp
                let result = format repo
                Expect.equal result.Outcome Finished "outcome"
                Expect.isEmpty result.Findings "findings"

            testCase "a file that Fantomas cannot read fails the step"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom
                        [
                            ".config/dotnet-tools.json", ofThisRepository "dotnet-tools.json"
                            "global.json", ofThisRepository "global.json"
                            "B.fs", "module B\nlet (((\n"
                        ]

                match (format repo).Outcome with
                | Failed(reason, _) -> Expect.stringContains reason "could not read 1 files" "reason"
                | other -> failtest $"{other}"

            testCase "without Fantomas the step fails and says how to install it"
            <| fun () ->
                let empty = "{ \"version\": 1, \"isRoot\": true, \"tools\": {} }"

                use repo =
                    FixtureRepo.CreateFrom [ ".config/dotnet-tools.json", empty; "B.fs", goodFSharp ]

                match (format repo).Outcome with
                | Failed(reason, _) ->
                    Expect.stringStarts reason "GATE002" "reason"
                    Expect.stringContains reason "dotnet tool install fantomas" "how"
                | other -> failtest $"{other}"

            testCase "what Fantomas says about files, on every system"
            <| fun () ->
                let judge exitCode (lines: string list) =
                    FormatStep.judgeFantomas ((<>) "./ignored.fs") exitCode (String.concat "\n" lines)
                    |> Result.mapError snd

                let unformatted =
                    [ "! .\\a b.fs needs formatting."; "! ./c.fs needs formatting."; "" ]

                let unreadable name =
                    $"x {name} could not be parsed by Fantomas:"

                Expect.equal (judge 0 [ "" ]) (Ok []) "nothing"
                Expect.equal (judge 99 unformatted) (Ok [ ".\\a b.fs"; "./c.fs" ]) "to format"
                Expect.equal (judge 1 (unreadable "./d.fs" :: unformatted)) (Error [ "./d.fs" ]) "not readable"
                Expect.equal (judge 1 [ unreadable "./ignored.fs" ]) (Ok []) "ignored by git"
                Expect.equal (judge 1 [ "something else" ]) (Error []) "another error"

                for line in [ "x ./e.fs is wrong in a new way"; "! ./e.fs is wrong in a new way" ] do
                    for exitCode in [ 0; 1; 99 ] do
                        Expect.equal (judge exitCode (line :: unformatted)) (Error [ line ]) line

            testCase "an unformatted file does not hide one that cannot be read"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom
                        [
                            "dotnet-tools.json", ofThisRepository "dotnet-tools.json"
                            "global.json", ofThisRepository "global.json"
                            "A.fs", "module A\n\nlet   f x =   x\n"
                            "B.fs", "module B\nlet (((\n"
                        ]

                match (format repo).Outcome with
                | Failed(reason, _) -> Expect.stringContains reason "could not read 1 files" "reason"
                | other -> failtest $"{other}"

            testCase "nothing runs without files of a language"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "README.md", "x" ]
                Expect.equal (format repo).Outcome Finished "outcome"

            testCase "a report that is not understood is an error"
            <| fun () ->
                for text in [ ""; "{}"; "[{}]"; "[1]"; "[{\"FileChanges\":[1],\"FilePath\":null}]" ] do
                    Expect.isError (FormatStep.readReport text) text
        ]
