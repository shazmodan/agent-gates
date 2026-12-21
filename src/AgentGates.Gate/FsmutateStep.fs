/// Runs fsmutate on the changed lines of a project (ADR-030).
module AgentGates.Gate.FsmutateStep

open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Core.Process
open AgentGates.Gate.Config
open AgentGates.Gate.Step

/// Largest output that is kept, in bytes.
let private maxOutput = 20 * 1024 * 1024

let private resultFile = "fsmutate.sarif"

/// The rule for a score that is too low.
let private tooLow = "FSM003"

/// The program and first arguments of the installed tool.
let installed: string * string list = "dotnet", [ Tools.fsmutate.Command ]

/// Survivors fail the gate only together with the score: they say which tests are missing. With a score that is good
/// enough they are for information.
let private judge (findings: Finding list) : Finding list =
    if findings |> List.exists (fun f -> f.RuleId = tooLow) then
        findings
    else
        findings |> List.map (fun f -> { f with Severity = Severity.Note })

/// Runs the tool on the lines that were added since the commit `since`.
let run
    (executable: string, firstArgs: string list)
    (root: string)
    (since: string)
    (threshold: int)
    (mutation: Mutation)
    (step: Step)
    : Async<StepResult> =
    async {
        let redact = Redact.forThisProcess ()

        let failed reason output =
            failed step.Id reason output |> redactResult redact

        match OutputDirectory.forStep root step.Id with
        | Error reason -> return failed reason []
        | Ok _ ->
            let args =
                [
                    yield! firstArgs
                    "--project"
                    mutation.Project
                    for tests in mutation.Tests do
                        "--tests"
                        tests
                    "--since"
                    since
                    "--threshold"
                    string threshold
                    "--format"
                    "sarif"
                    "--output"
                    $".gate/run/{step.Id}/{resultFile}"
                ]

            let! outcome =
                Process.run
                    { Process.spec executable args root with
                        Timeout = step.Timeout
                        MaxOutputBytes = maxOutput
                    }

            match outcome with
            | Error e -> return failed (Process.describe e) []
            | Ok result when isMissingTool Tools.fsmutate.Command result ->
                return
                    failed
                        ("GATE002: fsmutate is not installed; use `dotnet tool restore` or "
                         + "`dotnet tool install AgentGates.FsMutate`")
                        (lastLines redact result)
            | Ok result when result.ExitCode <> 0 && result.ExitCode <> 1 ->
                return failed $"fsmutate ended with exit code {result.ExitCode}" (lastLines redact result)
            | Ok result ->
                match SarifInput.read root step.Id resultFile with
                | Error reason -> return failed $"fsmutate gave no result: {reason}" (lastLines redact result)
                // The tool ends with 1 for a low score, so a result that says something else is not all of it.
                | Ok found when
                    (found.Findings |> List.exists (fun f -> f.RuleId = tooLow))
                    <> (result.ExitCode = 1)
                    ->
                    return
                        failed
                            $"fsmutate ended with exit code {result.ExitCode}, which does not fit its result"
                            (lastLines redact result)
                | Ok found ->
                    return
                        {
                            Id = step.Id
                            Outcome = Finished
                            Findings = judge found.Findings
                            Rules = [ "FSM001"; "FSM002"; tooLow ] |> List.map Hints.rule
                            Unplaced = found.Unplaced
                            // It only looks at the change.
                            FailOn = Some Severity.Warning
                            Duration = result.Duration
                        }
                        |> redactResult redact
    }
