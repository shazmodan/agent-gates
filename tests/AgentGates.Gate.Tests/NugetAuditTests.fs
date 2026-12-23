/// Packages with known vulnerabilities. What `dotnet` says is given, so that no test needs the network.
module AgentGates.Gate.Tests.NugetAuditTests

open System
open System.IO
open Expecto
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Gate
open AgentGates.Gate.Classify
open AgentGates.Gate.Config
open AgentGates.Gate.NugetAuditStep
open AgentGates.Gate.Step
open AgentGates.TestSupport.FixtureRepo

let private advisory = "https://github.com/advisories/GHSA-5crp-9r3c-p9vr"

let private packageJson id version severity =
    $"{{ \"id\": \"{id}\", \"resolvedVersion\": \"{version}\", \"vulnerabilities\": [ {{ \"severity\": \"{severity}\", \"advisoryurl\": \"{advisory}\" }} ] }}"

let private projectJson (project: string) (direct: string list) (transitive: string list) =
    let list items = String.concat ", " items

    let framework name =
        $"{{ \"framework\": \"{name}\", \"topLevelPackages\": [ {list direct} ], \"transitivePackages\": [ {list transitive} ] }}"

    let frameworks = list [ framework "net8.0"; framework "net10.0" ]
    $"{{ \"path\": \"{project}\", \"frameworks\": [ {frameworks} ] }}"

/// As `dotnet list package --vulnerable --include-transitive --format json` writes it.
let private reportJson (projects: string list) =
    let projects = String.concat ", " projects

    "{ \"version\": 1, \"parameters\": \"--vulnerable --include-transitive\", \"sources\": [], "
    + $"\"projects\": [ {projects} ] }}"

let private problemJson level =
    $"{{ \"version\": 1, \"problems\": [ {{ \"text\": \"something\", \"level\": \"{level}\" }} ], \"projects\": [ {{ \"path\": \"/r/a.csproj\" }} ] }}"

let private readTests =
    testCase "the output of dotnet"
    <| fun () ->
        let json =
            reportJson
                [
                    projectJson "/r/a.csproj" [ packageJson "X" "1.0" "High" ] [ packageJson "Y" "2.0" "Low" ]
                ]

        let report = Expect.wantOk (readReport json) "read"

        Expect.equal
            (report.Packages
             |> List.map (fun p -> p.Project, p.Id, p.Version, p.IsTransitive, p.Severity))
            [
                "/r/a.csproj", "X", "1.0", false, "High"
                "/r/a.csproj", "Y", "2.0", true, "Low"
            ]
            "once for two frameworks"

        Expect.equal report.Projects 1 "one project"

        let ofProblem level =
            let report = Expect.wantOk (readReport (problemJson level)) "read"
            report.Errors, report.Warnings

        Expect.equal (ofProblem "error") ([ "something" ], []) "an error"
        Expect.equal (ofProblem "other") ([ "something" ], []) "not known"
        Expect.equal (ofProblem "warning") ([], [ "something" ]) "a warning"

        for text in [ ""; "Restore failed"; "[]"; "{ \"projects\": 1 }" ] do
            Expect.isError (readReport text) text

let private step: Step =
    {
        Id = "audit"
        Work = Builtin NugetAudit
        Args = []
        Modes = set [ Full ]
        DependsOn = []
        Timeout = TimeSpan.FromMinutes 1.0
        Threshold = None
    }

/// Runs the step in a working tree. `dotnet` says what the file `audit.json` in it has.
let private audit (exitCode: int) (root: string) : Async<StepResult> =
    NugetAuditStep.run (Helper.command [ "show"; "audit.json"; string exitCode ]) root (Some "a.csproj") step

/// Runs the step on the base and on the change, as the gate does.
let private compare (repo: FixtureRepo) : (string * FindingClass) list =
    let directory = tempDirectory "agent-gates-cache"

    try
        let sha = (repo.Git [ "rev-parse"; "HEAD" ]).Trim()

        let setting: Baseline.Setting =
            {
                Directory = directory
                Repo = repo.Open()
                BaseSha = sha
                ConfigText = ""
                Refresh = false
                RunStep = fun tree _ -> audit 0 (Git.repoRoot tree)
                Models = System.Collections.Generic.Dictionary()
            }

        let baselines = Baseline.run setting [ step ] |> Async.RunSynchronously

        let found = Expect.wantOk baselines "a baseline"
        let before = Expect.wantOk (found["audit"]) "it ran on the base"

        let now = audit 0 repo.Root |> Async.RunSynchronously
        Expect.equal now.Outcome Finished "it ran"

        let diff = Git.unifiedDiff (repo.Open()) sha None [] |> Async.RunSynchronously

        let diff = Expect.wantOk (Diff.parse (Expect.wantOk diff "a diff")) "parsed"

        byBaseline (changesOf false diff []) before now.Findings
        |> List.map (fun (finding, findingClass) ->
            (finding.Location |> Option.map _.Path |> Option.defaultValue ""), findingClass)
    finally
        deleteTreeWithRetry directory

let private x = packageJson "Newtonsoft.Json" "12.0.1" "High"

let private inTree name direct transitive =
    projectJson ("{root}/" + name) direct transitive

let private stepTests =
    testList
        "Audit step"
        [
            testCase "a vulnerability is a regression only when the change added the reference"
            <| fun () ->
                let before = [ inTree "a.csproj" [] []; inTree "b.csproj" [ x ] [] ]

                use repo =
                    FixtureRepo.CreateFrom [ "audit.json", reportJson before; "a.csproj", "old"; "b.csproj", "old" ]

                Expect.equal (compare repo) [ "b.csproj", Legacy ] "it was there"
                repo.Write("a.csproj", "new")
                repo.Write("audit.json", reportJson [ inTree "a.csproj" [ x ] []; inTree "b.csproj" [ x ] [] ])

                Expect.equal
                    (compare repo |> List.sort)
                    [ "a.csproj", New; "b.csproj", Legacy ]
                    "the project that changed has the new one"

            testCase "another version, and a package that comes with others"
            <| fun () ->
                let y version = packageJson "Y" version "Low"

                use repo =
                    FixtureRepo.CreateFrom
                        [
                            "audit.json", reportJson [ inTree "a.csproj" [ y "1.0" ] [] ]
                            "a.csproj", ""
                        ]

                repo.Write("audit.json", reportJson [ inTree "a.csproj" [ y "1.1" ] [ x ] ])

                Expect.equal
                    (compare repo |> List.map snd |> List.sort)
                    [ New; New; Fixed ]
                    "found in the result, whatever the project files look like"

            testCase "a renamed project brings nothing"
            <| fun () ->
                use repo =
                    FixtureRepo.CreateFrom
                        [
                            "audit.json", reportJson [ inTree "a.csproj" [ x ] [] ]
                            "a.csproj", "some text"
                        ]

                repo.Git [ "mv"; "a.csproj"; "b.csproj" ] |> ignore
                repo.Write("audit.json", reportJson [ inTree "b.csproj" [ x ] [] ])
                Expect.equal (compare repo) [ "b.csproj", Legacy ] "old"

            testCase "what a finding says"
            <| fun () ->
                let json =
                    reportJson [ inTree "src/a.csproj" [ x ] [ packageJson "Y" "2.0" "Moderate" ] ]

                use repo = FixtureRepo.CreateFrom [ "audit.json", json; "src/a.csproj", "" ]
                let result = audit 0 repo.Root |> Async.RunSynchronously

                Expect.equal
                    (result.Findings
                     |> List.map (fun f -> f.RuleId, f.Severity, f.Location.Value.Path, f.Message))
                    [
                        ("GATE040",
                         Severity.Error,
                         "src/a.csproj",
                         $"package Newtonsoft.Json 12.0.1 has a known vulnerability (high): {advisory}")
                        ("GATE040",
                         Severity.Warning,
                         "src/a.csproj",
                         $"package Y 2.0, which comes with another package, has a known vulnerability (moderate): {advisory}")
                    ]
                    "both"

            testCase "an audit that is not complete is no clean result"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "a.csproj", "" ]

                let run json code =
                    repo.Write("audit.json", json)
                    audit code repo.Root |> Async.RunSynchronously

                let outcome json code =
                    match (run json code).Outcome with
                    | Failed(reason, output) -> reason + String.concat "" output
                    | other -> failtest $"{other}"

                Expect.stringContains (outcome (problemJson "error") 0) "something" "an error"
                Expect.stringContains (outcome "{ \"projects\": [] }" 0) "no project" "nothing"
                Expect.stringContains (outcome (reportJson [ projectJson "/x" [] [] ]) 1) "exit code 1" "exit code"
                Expect.stringContains (outcome "Restore failed" 0) "could not read" "no JSON"

                let warned = List.exactlyOne (run (problemJson "warning") 0).Findings
                Expect.equal warned.RuleId "GATE041" "a finding"
                Expect.isTrue (isRegression New warned) "a change that brings it does not pass"

                repo.Write("audit.json", reportJson [ projectJson "/x" [] [] ])
                repo.Commit "clean" |> ignore
                repo.Write("audit.json", problemJson "warning")
                Expect.equal (compare repo) [ "", New ] "brought by the change"
                repo.Commit "warned" |> ignore
                Expect.equal (compare repo) [ "", Legacy ] "there before"

            testCase "the report says when nothing was compared"
            <| fun () ->
                let config =
                    "{ \"steps\": [ { \"id\": \"audit\", \"builtin\": \"nuget-audit\", \"modes\": [ \"fast\" ] } ] }"

                use repo = FixtureRepo.CreateFrom [ "gate.json", config ]
                use out = new StringWriter()
                use err = new StringWriter()
                let args = [| "--since"; "HEAD"; "--no-baseline" |]

                let host: Cli.Host =
                    {
                        CacheDirectory = Error "not used"
                        StepSummary = None
                        Analyzers = FSharpAnalyzersStep.installed
                        Sightlines = SightlinesStep.installed
                        Fsmutate = FsmutateStep.installed
                        Stryker = StrykerStep.installed
                    }

                // There is no project, so the step fails without the network.
                let code = Cli.runWith host repo.Root Threading.CancellationToken.None out err args

                Expect.equal code 1 "failed"
                Expect.stringContains (out.ToString()) "every finding counts as new for audit" "said"
        ]

[<Tests>]
let tests = testList "Audit of packages" [ readTests; stepTests ]
