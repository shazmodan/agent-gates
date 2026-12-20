/// Steps with real programs, and whole runs.
module AgentGates.Gate.Tests.GateTests

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open Expecto
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Gate
open AgentGates.Gate.Config
open AgentGates.Gate.Step
open AgentGates.TestSupport.FixtureRepo

let private sarifOf (findings: Finding list) =
    Sarif.write
        [
            {
                ToolName = "arch-rules"
                ToolVersion = "1.0.0"
                InformationUri = None
                Rules =
                    [
                        {
                            Id = "A1"
                            ShortDescription = "Layers"
                            HelpUri = None
                            HelpText = Some "Move it."
                            DefaultLevel = Severity.Error
                        }
                    ]
                Findings = findings
            }
        ]

let private finding path line : Finding =
    {
        Tool = "arch-rules"
        RuleId = "A1"
        Severity = Severity.Error
        Message = $"wrong layer in line {line}"
        Location =
            Some
                { fileLocation path with
                    StartLine = line
                    StartColumn = 1
                    EndLine = line
                }
        Fingerprint = ""
        Properties = Map.empty
    }

/// A repository with a file that the small program `copy` gives as its result.
let private withResult (text: string) =
    FixtureRepo.CreateFrom [ "src/A.cs", "a\n"; "result.json", text ]

let private resultFile = "{out}/a.sarif"

/// A step that runs a small program and, when `file` is given, reads its result.
let private stepOf (file: string option) (args: string list) : Step * Command =
    let executable, args = Helper.command args

    {
        Id = "a"
        Work = Builtin Build
        Args = args
        Modes = set [ Fast ]
        DependsOn = []
        Timeout = TimeSpan.FromMinutes 1.0
        Threshold = None
    },
    {
        Executable = executable
        Sarif = file
        Baseline = false
    }

let private copy (exitCode: int) =
    stepOf (Some resultFile) [ "copy"; "result.json"; resultFile; string exitCode ]

let private runIn (repo: FixtureRepo) (step: Step, command: Command) =
    CommandStep.run repo.Root step command |> Async.RunSynchronously

let private reasonOf (result: StepResult) =
    match result.Outcome with
    | Failed(reason, output) -> reason, output
    | Finished
    | Skipped _ -> failtest "the step did not fail"

let private isRunning (pid: int) =
    try
        use p = Process.GetProcessById pid
        not p.HasExited
    with :? ArgumentException ->
        false

[<Tests>]
let commandTests =
    testList
        "Command steps"
        [
            testCase "the findings of a program, with places in the repository"
            <| fun () ->
                use repo = withResult ""

                let places =
                    [
                        "src/A.cs"
                        Path.Combine(repo.Root, "src", "A.cs")
                        Path.Combine(Path.GetTempPath(), "A.cs")
                        "../A.cs"
                    ]

                repo.Write("result.json", sarifOf (places |> List.mapi (fun i path -> finding path (i + 1))))
                let result = runIn repo (copy 0)
                Expect.equal result.Outcome Finished "outcome"

                Expect.equal
                    (result.Findings
                     |> List.map (fun f -> f.Location |> Option.map (fun l -> l.Path, l.StartLine)))
                    [ Some("src/A.cs", 1); Some("src/A.cs", 2); None; None ]
                    "places"

                Expect.equal (result.Rules |> List.map _.HelpText) [ Some "Move it." ] "hints"
                let prints = result.Findings |> List.map _.Fingerprint
                Expect.equal prints[0] prints[1] "messages that differ in a number only"
                Expect.equal prints[0].Length 16 "a fingerprint for a tool that gives none"

            testCase "exit code 1 is fine with findings, and a failure without"
            <| fun () ->
                use repo = withResult (sarifOf [ finding "src/A.cs" 1 ])
                Expect.equal (runIn repo (copy 1)).Outcome Finished "with findings"
                let other = runIn repo (copy 2)
                Expect.stringContains (fst (reasonOf other)) "exit code 2" "another exit code"
                Expect.equal other.Findings.Length 1 "its findings are still there"
                repo.Write("result.json", sarifOf [])
                Expect.stringContains (fst (reasonOf (runIn repo (copy 1)))) "exit code 1" "without"

            testCase "a result that is no SARIF fails the step"
            <| fun () ->
                for text in [ "{ \"runs\": "; "{}"; "" ] do
                    use repo = withResult text
                    let reason, _ = reasonOf (runIn repo (copy 0))
                    Expect.stringContains reason "could not read SARIF" text

            testCase "a result of an earlier run is not used"
            <| fun () ->
                use repo = withResult (sarifOf [])
                Expect.equal (runIn repo (copy 0)).Outcome Finished "first run"
                let second = stepOf (Some resultFile) [ "print"; "nothing"; "0" ]
                let reason, _ = reasonOf (runIn repo second)
                Expect.stringContains reason "did not write" "second run"

            testCase "a program that fails shows its last lines, safe to print"
            <| fun () ->
                use repo = withResult ""

                let reason, output =
                    reasonOf (runIn repo (stepOf None [ "print"; "broken\u0007 {other} $HOME"; "4" ]))

                Expect.stringContains reason "exit code 4" "reason"
                Expect.equal output [ "broken {other} $HOME" ] "output"

            testCase "a program that does not exist fails the step"
            <| fun () ->
                use repo = withResult ""
                let step, command = stepOf None []

                let reason, _ =
                    reasonOf (
                        runIn
                            repo
                            (step,
                             { command with
                                 Executable = "no-such-program"
                             })
                    )

                Expect.stringContains reason "no-such-program" "names it"

            testCase "a step that takes too long is stopped with everything it started"
            <| fun () ->
                use repo = withResult ""
                let file = repo.FullPath "child.txt"
                let step, command = stepOf None [ "sleep-with-child"; file ]

                let reason, _ =
                    reasonOf (
                        runIn
                            repo
                            ({ step with
                                Timeout = TimeSpan.FromSeconds 10.0
                             },
                             command)
                    )

                Expect.stringContains reason "timed out" "reason"
                let child = int (File.ReadAllText file)
                let watch = Stopwatch.StartNew()

                while isRunning child && watch.Elapsed < TimeSpan.FromSeconds 10.0 do
                    Threading.Thread.Sleep 100

                Expect.isFalse (isRunning child) "the child was stopped"

            for place in [ ".gate"; ".gate/run"; ".gate/run/a" ] do
                testCase $"a step does not write through a link: {place}"
                <| fun () ->
                    use repo = withResult (sarifOf [])
                    let outside = tempDirectory "agent-gates-outside"
                    File.WriteAllText(Path.Combine(outside, "keep"), "x")
                    let link = repo.FullPath place
                    Directory.CreateDirectory(Path.GetDirectoryName link) |> ignore
                    createDirectoryLink link outside

                    try
                        let reason, _ = reasonOf (runIn repo (copy 0))
                        Expect.stringContains reason "link" "reason"
                        Expect.equal (Directory.GetFileSystemEntries outside).Length 1 "nothing changed there"
                    finally
                        deleteLink link
                        deleteTree outside
        ]

/// The text of a step in gate.json.
let private json (id: string) (more: string) (executable: string, args: string list) =
    let executable, args =
        JsonSerializer.Serialize executable, JsonSerializer.Serialize args

    $"{{ \"id\": \"{id}\", \"command\": {executable}, \"args\": {args}{more} }}"

/// A step that gives the findings in result.json.
let private arch =
    Helper.command [ "copy"; "result.json"; resultFile; "0" ]
    |> json "arch" $", \"produces\": {{ \"sarif\": \"{resultFile}\" }}"

let private runGate (repo: FixtureRepo) (steps: string list) (args: string list) =
    use out = new StringWriter()
    use err = new StringWriter()
    let steps = String.Join(",\n", steps)
    repo.Write("gate.json", $"{{ \"steps\": [ {steps} ] }}")

    let code =
        Cli.runIn repo.Root Threading.CancellationToken.None out err (Array.ofList args)

    code, out.ToString(), err.ToString()

/// A repository in which the second line of `src/A.cs` is new.
let private changedWith (findings: Finding list) =
    let repo = FixtureRepo.CreateFrom [ "src/A.cs", "1\n2\n3\n" ]
    repo.Write("src/A.cs", "1\nnew\n2\n3\n")
    repo.Write("result.json", sarifOf findings)
    repo

[<Tests>]
let gateTests =
    testList
        "Gate"
        [
            testCase "only findings on changed lines fail"
            <| fun () ->
                use repo = changedWith [ finding "src/A.cs" 2; finding "src/A.cs" 3 ]
                let code, out, err = runGate repo [ arch ] []
                Expect.equal code 1 (out + err)
                Expect.stringContains out "error arch A1 src/A.cs:2:1: wrong layer in line 2" "the new one"
                Expect.stringContains out "1 regressions, 1 legacy, 0 notes" "counts"
                repo.Write("result.json", sarifOf [ finding "src/A.cs" 3 ])
                let code, out, err = runGate repo [ arch ] []
                Expect.equal code 0 (out + err)
                Expect.stringContains out "PASS" "result"

            testCase "a step that cannot run fails the gate, and the others still run"
            <| fun () ->
                use repo = changedWith [ finding "src/A.cs" 2 ]
                let missing = "no-such-program", []

                let steps =
                    [
                        json "missing" "" missing
                        json "after" ", \"dependsOn\": [\"missing\"]" missing
                        arch
                    ]

                let code, out, err = runGate repo steps [ "--format"; "agent" ]
                Expect.equal code 1 err
                use report = JsonDocument.Parse out

                let stepsIn (name: string) =
                    report.RootElement.GetProperty(name).EnumerateArray()
                    |> Seq.map (fun item -> item.GetProperty("step").GetString())
                    |> List.ofSeq

                Expect.equal (stepsIn "failedSteps") [ "missing" ] "failed"
                Expect.equal (stepsIn "skippedSteps") [ "after" ] "skipped"
                Expect.equal (stepsIn "regressions") [ "arch" ] "still ran"

            testCase "a builtin that this version cannot run fails the gate"
            <| fun () ->
                use repo = changedWith []
                let code, out, _ = runGate repo [ "{ \"id\": \"b\", \"builtin\": \"build\" }" ] []
                Expect.equal code 1 "exit code"
                Expect.stringContains out "'build'" "names it"

            testCase "--output writes the report, and .gate/last.sarif is always there but not in git"
            <| fun () ->
                use repo = changedWith [ finding "src/A.cs" 2 ]
                let file = repo.FullPath "out/report.json"

                let code, out, err = runGate repo [ arch ] [ "--format"; "agent"; "--output"; file ]

                Expect.equal code 1 err
                Expect.isEmpty out "standard output"
                use report = JsonDocument.Parse(File.ReadAllText file)
                Expect.equal (report.RootElement.GetProperty("result").GetString()) "fail" "report"
                Expect.isOk (Sarif.read (File.ReadAllText(repo.FullPath ".gate/last.sarif"))) "SARIF"
                Expect.isFalse (repo.Git([ "status"; "--porcelain" ]).Contains ".gate") "not in git"

            testCase "changes that git hides are a tool error"
            <| fun () ->
                use repo = changedWith []
                repo.Git [ "update-index"; "--skip-worktree"; "src/A.cs" ] |> ignore
                let code, _, err = runGate repo [ arch ] []
                Expect.equal code 2 "exit code"
                Expect.stringContains err "src/A.cs" "names it"

            for args in
                [
                    [ "--fast"; "--full" ]
                    [ "--max-findings"; "-1" ]
                    [ "--only"; "no-such-step" ]
                    [ "--since=no-such-branch" ]
                    [ "--since=--output=x" ]
                    [ "--since=main..HEAD" ]
                    [ "--output"; ".git/x" ]
                ] do
                let name = String.Join(" ", args)

                testCase $"a tool error before a step runs: {name}"
                <| fun () ->
                    use repo = changedWith []

                    let args = args |> List.map (fun a -> if a = ".git/x" then repo.FullPath a else a)

                    let code, out, err = runGate repo [ arch ] args
                    Expect.equal code 2 out
                    Expect.isNotEmpty err "why"
                    Expect.isFalse (Directory.Exists(repo.FullPath ".gate")) "nothing ran"

            testCase "a linked gate.json is refused"
            <| fun () ->
                use repo = changedWith []
                let outside = tempDirectory "agent-gates-outside"
                let link = repo.FullPath "gate.json"
                // A link to a directory, which every user of Windows can make.
                createDirectoryLink link outside

                try
                    use out = new StringWriter()
                    use err = new StringWriter()

                    let code = Cli.runIn repo.Root Threading.CancellationToken.None out err [||]

                    Expect.equal code 2 "exit code"
                    Expect.stringContains (err.ToString()) "link" "why"
                finally
                    deleteLink link
                    deleteTree outside
        ]
