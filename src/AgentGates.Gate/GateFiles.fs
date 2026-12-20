/// Reports changes of the files that decide what the gate runs. No step can do that: a change could remove the
/// step, or replace its program (ADR-018).
module AgentGates.Gate.GateFiles

open System
open System.IO
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Gate.Step

/// The name in the reports. No step of `gate.json` can have it, because of the parentheses.
let stepId = "(gate)"

/// Files at the top of the repository: the steps, the programs, where packages come from, and the SDK.
let private atTop =
    [
        "gate.json"
        "dotnet-tools.json"
        ".config/dotnet-tools.json"
        "nuget.config"
        "global.json"
    ]

/// Files in any directory: arguments of the build, and what Fantomas does not look at.
let private anywhere = [ "directory.build.rsp"; "msbuild.rsp"; ".fantomasignore" ]

/// Whether a path of the repository decides what the gate runs. In any case: some systems do not look at it.
let isGuarded (path: string) : bool =
    let path = path.ToLowerInvariant()

    List.contains path atTop
    || List.contains (path.Substring(path.LastIndexOf '/' + 1)) anywhere

let private rule: Sarif.ReadRule =
    {
        Id = "GATE003"
        ShortDescription = Some "Files of the gate changed"
        HelpText =
            Some
                "Undo it, or make it a change of its own. A person who looked at it can run the gate with --accept-gate-change."
    }

let private findingFor (message: string) (path: string) : Finding =
    {
        Tool = "gate"
        RuleId = rule.Id
        Severity = Severity.Error
        Message = message
        Location = Some(fileLocation path)
        Fingerprint = fingerprint "gate" rule.Id path "" message
        Properties = Map.empty
    }

/// The guarded files at the top that are on the disk, with the names that they have there.
let private onDisk (root: string) : string list =
    [ "", root; ".config/", Path.Combine(root, ".config") ]
    |> List.collect (fun (prefix, directory) ->
        if Directory.Exists directory then
            Directory.EnumerateFiles directory
            |> Seq.map (fun file -> prefix + Path.GetFileName file)
            |> Seq.filter isGuarded
            |> List.ofSeq
        else
            [])

/// The base is that of change-guard. `otherwise` is for a repository where that has none: there is no main
/// branch, or it is checked out and only uncommitted changes can be seen.
let private findBase (repo: Git.Repo) (chosen: string option) (otherwise: string) =
    async {
        match! ChangeGuardStep.findBase repo chosen with
        | Error _ when chosen.IsNone -> return Ok otherwise
        | Error reason -> return Error reason
        | Ok since ->
            let! sha = Git.mergeBase repo since "HEAD"
            return sha |> Result.mapError Git.describe
    }

/// A result with an error for each guarded file that the change touches, or that git does not know. None when
/// there is nothing to say.
let check (repo: Git.Repo) (chosen: string option) (otherwise: string) : Async<Result<StepResult option, string>> =
    async {
        match! findBase repo chosen otherwise with
        | Error reason -> return Error reason
        | Ok baseSha ->
            let! changed = Git.nameStatus repo baseSha None
            let! untracked = Git.untrackedFiles repo
            let! tracked = Git.listFiles repo None

            match changed, untracked, tracked with
            | Error e, _, _
            | _, Error e, _
            | _, _, Error e -> return Error(Git.describe e)
            | Ok changed, Ok untracked, Ok tracked ->
                let untracked = untracked |> List.map _.Value

                let touched =
                    changed
                    |> List.collect (fun change -> change.Path :: Option.toList change.OldPath)
                    |> List.map _.Value
                    |> List.append untracked
                    |> List.distinct
                    |> List.filter isGuarded

                // In no diff, so that nobody would see what is in it.
                let ignored =
                    onDisk (Git.repoRoot repo)
                    |> List.filter (fun path ->
                        tracked @ untracked
                        |> List.exists (fun known -> known.Equals(path, StringComparison.OrdinalIgnoreCase))
                        |> not)

                let findings =
                    (touched
                     |> List.map (findingFor "the change touches this file, which decides what the gate runs"))
                    @ (ignored
                       |> List.map (findingFor "git ignores this file, which decides what the gate runs"))

                if findings.IsEmpty then
                    return Ok None
                else
                    return
                        Ok(
                            Some
                                { failed stepId "" [] with
                                    Outcome = Finished
                                    Findings = findings
                                    Rules = [ rule ]
                                    FailOn = Some Severity.Error
                                }
                        )
    }
