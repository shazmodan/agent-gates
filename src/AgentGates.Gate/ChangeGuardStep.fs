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

/// Files that decide which programs the gate runs, or what they look at. Change-guard cannot guard them: one of
/// them says which program change-guard is.
let private isGuarded (path: string) =
    let path = path.ToLowerInvariant()

    path = "dotnet-tools.json"
    || path = ".config/dotnet-tools.json"
    || path = ".fantomasignore"
    || path.EndsWith("/.fantomasignore", System.StringComparison.Ordinal)

let private guardRule: Sarif.ReadRule =
    {
        Id = "GATE003"
        ShortDescription = Some "Tools of the gate changed"
        HelpText = Some "Change the tools of the gate in a change of their own, and let a person look at it."
    }

/// An error for each guarded file that the change touches.
let private guardedChanges (repo: Git.Repo) (baseSha: string) : Async<Result<Finding list, string>> =
    async {
        let! tracked = Git.nameStatus repo baseSha None
        let! untracked = Git.untrackedFiles repo

        match tracked, untracked with
        | Error e, _
        | _, Error e -> return Error(Git.describe e)
        | Ok tracked, Ok untracked ->
            return
                tracked
                |> List.collect (fun change -> change.Path :: Option.toList change.OldPath)
                |> List.append untracked
                |> List.map _.Value
                |> List.distinct
                |> List.filter isGuarded
                |> List.map (fun path ->
                    let message =
                        "this file decides what the gate runs or checks, and the change touches it"

                    {
                        Tool = "gate"
                        RuleId = guardRule.Id
                        Severity = Severity.Error
                        Message = message
                        Location = Some(fileLocation path)
                        Fingerprint = fingerprint "gate" guardRule.Id path "" message
                        Properties = Map.empty
                    })
                |> Ok
    }

/// Branches that a change starts from, the best first. Those of the server come first: work that was committed
/// on the local one would otherwise be its own base.
let private mainBranches =
    [ "origin/HEAD"; "origin/main"; "origin/master"; "main"; "master" ]

/// The base for change-guard: what the person gave, or the main branch. Never `since` of `gate.json`, which the
/// change itself can set to HEAD, so that nothing is seen, not even that (CG091). A local main branch that is
/// HEAD is refused for the same reason: what was committed on it would not be seen.
let findBase (repo: Git.Repo) (chosen: string option) : Async<Result<string, string>> =
    let rec first refs =
        async {
            match refs with
            | [] -> return Error "there is no main branch to compare with; give one with --since"
            | ref :: rest ->
                match! Git.resolveCommit repo ref with
                | Error _ -> return! first rest
                | Ok sha when ref.StartsWith("origin/", System.StringComparison.Ordinal) -> return Ok sha
                | Ok sha ->
                    match! Git.resolveCommit repo "HEAD" with
                    | Ok head when head = sha ->
                        return
                            Error
                                $"'{ref}' is what is checked out, so commits on it would not be checked; give a base with --since (HEAD for uncommitted changes only)"
                    | _ -> return Ok sha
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

        let! guarded =
            match since with
            | Error reason -> async.Return(Error reason)
            | Ok since ->
                async {
                    match! Git.mergeBase repo since "HEAD" with
                    | Error e -> return Error(Git.describe e)
                    | Ok baseSha -> return! guardedChanges repo baseSha
                }

        match since, guarded, OutputDirectory.forStep root step.Id with
        | Error reason, _, _
        | _, Error reason, _
        | _, _, Error reason -> return failed reason []
        | Ok since, Ok guarded, Ok _ ->
            // Also when the tool does not run: that can be the reason.
            let failed reason output =
                { failed reason output with
                    Findings = guarded
                    Rules = [ guardRule ]
                    FailOn = Some failOn
                }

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
                            Findings = guarded @ found.Findings
                            Rules = guardRule :: found.Rules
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
