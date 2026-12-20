/// Runs change-guard, which looks at the change itself.
module AgentGates.Gate.ChangeGuardStep

open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Core.Process
open AgentGates.Gate.Config
open AgentGates.Gate.Step

/// Largest output that is kept, in bytes.
let private maxOutput = 20 * 1024 * 1024

let private resultFile = "change-guard.sarif"

/// The program and first arguments of the installed tool.
let installed: string * string list = "dotnet", [ "change-guard" ]

/// Branches that a change starts from, the best first. Those of the server come first: work that was committed
/// on the local one would otherwise be its own base.
let private mainBranches =
    [ "origin/HEAD"; "origin/main"; "origin/master"; "main"; "master" ]

/// The base for change-guard: what the person gave, or the main branch. Never `since` of `gate.json`, which the
/// change itself can set to HEAD, so that nothing is seen, not even that (CG091).
let findBase (repo: Git.Repo) (chosen: string option) : Async<Result<string, string>> =
    let rec first refs =
        async {
            match refs with
            | [] -> return Error "there is no main branch to compare with; give one with --since"
            | ref :: rest ->
                match! Git.resolveCommit repo ref with
                | Ok sha -> return Ok sha
                | Error _ -> return! first rest
        }

    match chosen with
    | None -> first mainBranches
    | Some ref ->
        async {
            let! sha = Git.resolveCommit repo ref
            return sha |> Result.mapError Git.describe
        }

/// Runs the tool. Its errors fail the gate, and its warnings when `failOn` says so, wherever they are.
let run
    (executable: string, firstArgs: string list)
    (repo: Git.Repo)
    (chosenBase: string option)
    (failOn: Severity)
    (step: Step)
    : Async<StepResult> =
    async {
        let root = Git.repoRoot repo
        let redact = Redact.forThisProcess ()

        let failed reason output =
            failed step.Id reason output |> redactResult redact

        let! since = findBase repo chosenBase

        match since, OutputDirectory.forStep root step.Id with
        | Error reason, _
        | _, Error reason -> return failed reason []
        | Ok since, Ok _ ->
            let args =
                firstArgs
                @ [
                    "--since"
                    since
                    "--format"
                    "sarif"
                    "--output"
                    $".gate/run/{step.Id}/{resultFile}"
                ]
                @ step.Args

            let! outcome =
                Process.run
                    { Process.spec executable args root with
                        Timeout = step.Timeout
                        MaxOutputBytes = maxOutput
                    }

            match outcome with
            | Error e -> return failed (Process.describe e) []
            | Ok result ->
                let output () = lastLines redact result

                match result.ExitCode, SarifInput.read root step.Id resultFile with
                | (0 | 1), Ok found ->
                    return
                        {
                            Id = step.Id
                            Outcome = Finished
                            Findings = found.Findings
                            Rules = found.Rules
                            Unplaced = found.Unplaced
                            FailOn = Some failOn
                            Duration = result.Duration
                        }
                        |> redactResult redact
                | 0, Error reason -> return failed reason (output ())
                // `dotnet` gives 1 for a command that it does not know.
                | 1, Error _ ->
                    return
                        failed
                            ("GATE002: change-guard did not run; if it is not installed, use `dotnet tool restore` or "
                             + "`dotnet tool install AgentGates.ChangeGuard`")
                            (output ())
                | code, _ -> return failed $"change-guard ended with exit code {code}" (output ())
    }
