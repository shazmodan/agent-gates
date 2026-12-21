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

/// Why there is no base.
type BaseProblem =
    /// Nothing went wrong, but there is no commit that the change can be compared with.
    | NoBase of reason: string
    | GitProblem of Git.GitError

/// A readable text for it.
let describeProblem (problem: BaseProblem) : string =
    match problem with
    | NoBase reason -> reason
    | GitProblem e -> Git.describe e

/// The base for change-guard: what the person gave, or the main branch. Never `since` of `gate.json`, which the
/// change itself can set to HEAD, so that nothing is seen, not even that (CG091). A local main branch that is
/// HEAD is refused for the same reason: what was committed on it would not be seen.
let findBase (repo: Git.Repo) (chosen: string option) : Async<Result<string, BaseProblem>> =
    let rec first refs =
        async {
            match refs with
            | [] -> return Error(NoBase "there is no main branch to compare with; give one with --since")
            | ref :: rest ->
                match! Git.resolveCommit repo ref with
                | Error(Git.InvalidRef _) -> return! first rest
                | Error e -> return Error(GitProblem e)
                | Ok sha when ref.StartsWith("origin/", System.StringComparison.Ordinal) -> return Ok sha
                | Ok sha ->
                    match! Git.resolveCommit repo "HEAD" with
                    | Ok head when head = sha ->
                        return
                            Error(
                                NoBase
                                    $"'{ref}' is the same commit as HEAD, so commits on it would not be checked; give a base with --since (HEAD for uncommitted changes only)"
                            )
                    | Ok _ -> return Ok sha
                    | Error e -> return Error(GitProblem e)
        }

    match chosen with
    | None -> first mainBranches
    | Some ref ->
        async {
            let! sha = Git.resolveCommit repo ref
            return sha |> Result.mapError GitProblem
        }

/// Runs the tool. Its errors fail the gate, and its warnings when `failOn` says so, wherever they are.
let run
    (executable: string, firstArgs: string list)
    (repo: Git.Repo)
    (chosenBase: string option)
    (failOn: Severity)
    (acceptGateChange: bool)
    (step: Step)
    : Async<StepResult> =
    async {
        let root = Git.repoRoot repo
        let redact = Redact.forThisProcess ()

        let failed reason output =
            failed step.Id reason output |> redactResult redact

        let! since = findBase repo chosenBase

        match since, OutputDirectory.forStep root step.Id with
        | Error problem, _ -> return failed (describeProblem problem) []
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

                let hasErrors (found: SarifInput.SarifResult) =
                    found.Findings |> List.exists (fun f -> f.Severity = Severity.Error)

                match result.ExitCode, SarifInput.read root step.Id resultFile with
                // The tool ends with 1 for errors, so a result that says something else is not all of it.
                | (0 | 1), Ok found when hasErrors found <> (result.ExitCode = 1) ->
                    return
                        failed
                            $"change-guard ended with exit code {result.ExitCode}, which does not fit its result"
                            (output ())
                | (0 | 1), Ok found ->
                    return
                        {
                            Id = step.Id
                            Outcome = Finished
                            Findings =
                                // A person accepted it for the whole gate (GATE003).
                                found.Findings
                                |> List.filter (fun f -> not (acceptGateChange && f.RuleId = "CG091"))
                            Rules = found.Rules
                            Unplaced = found.Unplaced
                            FailOn = Some failOn
                            Duration = result.Duration
                        }
                        |> redactResult redact
                | _ when firstArgs |> List.exists (fun command -> isMissingTool command result) ->
                    return
                        failed
                            ("GATE002: change-guard is not installed; use `dotnet tool restore` or "
                             + "`dotnet tool install AgentGates.ChangeGuard`")
                            (output ())
                | (0 | 1), Error reason -> return failed $"change-guard gave no result: {reason}" (output ())
                | code, _ -> return failed $"change-guard ended with exit code {code}" (output ())
    }
