/// The change-guard step with the tool of this repository.
module AgentGates.Gate.Tests.ChangeGuardTests

open System
open System.IO
open Expecto
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Gate
open AgentGates.Gate.Config
open AgentGates.Gate.Step
open AgentGates.TestSupport.FixtureRepo

let private stepWith args : Step =
    {
        Id = "change-guard"
        Work = Builtin ChangeGuard
        Args = args
        Modes = set [ Fast ]
        DependsOn = []
        Timeout = TimeSpan.FromMinutes 2.0
        Threshold = None
    }

/// The tool as the solution built it, for the same configuration and framework as these tests.
let private built: string * string list =
    let output =
        DirectoryInfo(Path.TrimEndingDirectorySeparator AppContext.BaseDirectory)

    let file =
        Path.Combine(
            output.Parent.Parent.Parent.Parent.Parent.FullName,
            "src",
            "AgentGates.ChangeGuard",
            "bin",
            output.Parent.Name,
            output.Name,
            "AgentGates.ChangeGuard.dll"
        )

    "dotnet", [ file ]

let private guardWith failOn accept tool (repo: FixtureRepo) since args =
    async {
        let! opened = Git.openRepo repo.Root
        return! ChangeGuardStep.run tool (Expect.wantOk opened "the repository") since failOn accept (stepWith args)
    }
    |> Async.RunSynchronously

let private guard = guardWith Severity.Error false

let private rules (result: StepResult) =
    result.Findings |> List.map _.RuleId |> List.sort

let private config since =
    $"{{ \"since\": \"{since}\", \"steps\": [ {{ \"id\": \"change-guard\", \"builtin\": \"change-guard\" }} ] }}"

let private git (repo: FixtureRepo) (args: string list) = repo.Git args |> ignore

let private commit (repo: FixtureRepo) =
    git repo [ "add"; "-A" ]
    git repo [ "commit"; "-m"; "change" ]

[<Tests>]
let tests =
    testList
        "Change-guard step"
        [
            testCase "the findings of the tool, all of them new"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom [ "src/A.cs", "class A { }\n"; "src/B.cs", "class B { }\n" ]

                repo.Write("src/A.cs", "#pragma warning disable CS8602\nclass A { }\n")
                let result = guard built repo (Some "HEAD") []
                Expect.equal result.Outcome Finished "outcome"
                Expect.equal (rules result) [ "CG001" ] "findings"
                Expect.equal result.FailOn (Some Severity.Error) "what fails"

                let scoped =
                    guardWith Severity.Warning false built repo (Some "HEAD") [ "--scope"; "other/**" ]

                Expect.equal (rules scoped) [ "CG001"; "CG050" ] "with its arguments"
                Expect.equal scoped.FailOn (Some Severity.Warning) "warnings fail when the policy says so"

            testCase "a change of gate.json cannot hide itself with its own base"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "gate.json", config "main" ]
                git repo [ "checkout"; "-b"; "work" ]
                repo.Write("gate.json", config "HEAD")
                commit repo
                Expect.equal (rules (guard built repo None [])) [ "CG091" ] "with the main branch"
                Expect.isEmpty (rules (guardWith Severity.Error true built repo None [])) "a person accepted it"
                Expect.isEmpty (rules (guard built repo (Some "HEAD") [])) "a person can choose"

            testCase "work that was committed on the local main branch is seen when the server has another one"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "gate.json", config "main" ]
                git repo [ "update-ref"; "refs/remotes/origin/main"; "HEAD" ]
                repo.Write("gate.json", config "HEAD")
                commit repo
                Expect.equal (rules (guard built repo None [])) [ "CG091" ] "findings"

            testCase "commits on the local main branch are not skipped in silence"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "a", "a" ]

                match (guard built repo None []).Outcome with
                | Failed(reason, _) -> Expect.stringContains reason "--since" "what to do"
                | other -> failtest $"{other}"

            testCase "an exit code that does not fit the result fails the step"
            <| fun () ->
                let error: Finding =
                    {
                        Tool = "change-guard"
                        RuleId = "CG001"
                        Severity = Severity.Error
                        Message = "m"
                        Location = None
                        Fingerprint = ""
                        Properties = Map.empty
                    }

                let sarif findings : string =
                    Sarif.write
                        [
                            {
                                ToolName = "change-guard"
                                ToolVersion = "1"
                                InformationUri = None
                                Rules = []
                                Findings = findings
                            }
                        ]

                use repo =
                    FixtureRepo.CreateFrom [ "none", sarif []; "error", sarif [ error ]; "corrupt", "{ \"runs\": " ]

                for source, exitCode, expected in
                    [
                        "none", "0", None
                        "error", "1", None
                        "none", "1", Some "does not fit"
                        "error", "0", Some "does not fit"
                        "corrupt", "1", Some "could not read SARIF"
                        "", "1", Some "did not write"
                    ] do
                    match
                        (guard (Helper.command [ "guard"; source; exitCode ]) repo (Some "HEAD") []).Outcome, expected
                    with
                    | Finished, None -> ()
                    | Failed(reason, _), Some expected ->
                        Expect.stringContains reason expected source
                        Expect.isFalse (reason.Contains "GATE002") "it is installed"
                    | other, _ -> failtest $"{source} {exitCode}: {other}"

            testCase "a base that does not exist, and an error of the tool, fail the step"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "a", "a" ]

                for since, args in [ Some "no-such-branch", []; Some "HEAD", [ "--no-such-option" ] ] do
                    match (guard built repo since args).Outcome with
                    | Failed(reason, _) -> Expect.isFalse (reason.Contains "GATE002") reason
                    | other -> failtest $"{other}"

            testCase "without the tool the step fails and says how to install it"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "a", "a" ]

                match (guard ("dotnet", [ "no-such-change-guard" ]) repo (Some "HEAD") []).Outcome with
                | Failed(reason, _) ->
                    Expect.stringStarts reason "GATE002" "reason"
                    Expect.stringContains reason "dotnet tool install AgentGates.ChangeGuard" "how"
                | other -> failtest $"{other}"
        ]
