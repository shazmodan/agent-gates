/// Reports changes of the files that decide what the gate runs. No step can do that: a change could remove the
/// step, or replace its program (ADR-018).
module AgentGates.Gate.GateFiles

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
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

/// Files in any directory: arguments of the build, what Fantomas does not look at, and the limits of the analyzers
/// for F#, and the rules of Sightlines.
let private anywhere =
    [
        "directory.build.rsp"
        "msbuild.rsp"
        ".fantomasignore"
        "fcc.json"
        "sightlines.json"
        // Its name up to version 0.1.2 (ADR-038): without this, rules could go away when it is renamed.
        "floorplan.json"
    ]

/// Whether a path of the repository decides what the gate runs. In any case: some systems do not look at it.
let isGuarded (path: string) : bool =
    let path = path.ToLowerInvariant()

    List.contains path atTop
    || List.contains (path.Substring(path.LastIndexOf '/' + 1)) anywhere

let private rule = Hints.rule "GATE003"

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

/// The directories that a path is in, each with a '/' at its end. The top of the repository is "".
let private directoriesOf (path: string) : string list =
    [
        for i in path.Length - 1 .. -1 .. 0 do
            if path[i] = '/' then
                path.Substring(0, i + 1)
    ]

/// The guarded files on the disk, with the names that they have there: at the top, and in every directory with
/// a known file in it or below it. Others, such as those of downloaded packages, have nothing that is built.
let private onDisk (root: string) (known: string list) : string list =
    let directories = HashSet<string>([ ""; ".config/" ], StringComparer.Ordinal)

    for path in known do
        directories.UnionWith(directoriesOf path)

    directories
    |> Seq.collect (fun prefix ->
        let directory = Path.Combine(root, prefix)

        if Directory.Exists directory then
            Directory.EnumerateFiles directory
            |> Seq.map (fun file -> prefix + Path.GetFileName file)
            |> Seq.filter isGuarded
            |> List.ofSeq
        else
            [])
    |> List.ofSeq

/// Whether names that differ in case only mean one file, as these systems commonly have it.
let ignoreCase = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()

/// The files with effect rules (`catalogs`) that a `sightlines.json` names: they can take rules away. Nothing for a file
/// that cannot be read, because Sightlines refuses it too.
let private catalogsOf (root: string) (config: string) : string list =
    let directory = Path.Combine(root, config.Substring(0, config.LastIndexOf '/' + 1))

    try
        match SarifInput.readOrdinary (Path.Combine(root, config)) with
        | Error _ -> []
        | Ok text ->
            use document =
                JsonDocument.Parse(text, JsonDocumentOptions(CommentHandling = JsonCommentHandling.Skip))

            match document.RootElement.TryGetProperty "catalogs" with
            | true, names ->
                [
                    for name in names.EnumerateArray() do
                        match Paths.toRepoPath root (Path.GetFullPath(Path.Combine(directory, name.GetString()))) with
                        | Ok path -> path.Value
                        // Sightlines refuses those outside of the directory.
                        | Error _ -> ()
                ]
            | false, _ -> []
    with
    | :? JsonException
    | :? InvalidOperationException
    | :? ArgumentException
    | :? NotSupportedException
    | :? IOException
    | :? UnauthorizedAccessException -> []

/// The base is that of change-guard, and there is no other: `since` of `gate.json` is part of what is checked.
let private findBase (repo: Git.Repo) (chosen: string option) =
    async {
        match! ChangeGuardStep.findBase repo chosen with
        | Error problem -> return Error problem
        | Ok since ->
            let! sha = Git.mergeBase repo since "HEAD"
            return sha |> Result.mapError ChangeGuardStep.GitProblem
    }

/// A result with an error for each guarded file that the change touches, or that git does not know. None when
/// there is nothing to say.
let check (repo: Git.Repo) (chosen: string option) : Async<Result<StepResult option, ChangeGuardStep.BaseProblem>> =
    async {
        match! findBase repo chosen with
        | Error problem -> return Error problem
        | Ok baseSha ->
            let! changed = Git.nameStatus repo baseSha None
            let! untracked = Git.untrackedFiles repo
            let! tracked = Git.listFiles repo None

            match changed, untracked, tracked with
            | Error e, _, _
            | _, Error e, _
            | _, _, Error e -> return Error(ChangeGuardStep.GitProblem e)
            | Ok changed, Ok untracked, Ok tracked ->
                let untracked = untracked |> List.map _.Value

                let comparison =
                    if ignoreCase then
                        StringComparer.OrdinalIgnoreCase
                    else
                        StringComparer.Ordinal

                let root = Git.repoRoot repo
                let known = tracked @ untracked

                // Those of the change are enough: another list of them is a change of the file with the list.
                let catalogs =
                    known
                    |> List.filter (fun path -> Path.GetFileName(path).ToLowerInvariant() = "sightlines.json")
                    |> List.collect (catalogsOf root)
                    |> List.distinct

                let isCatalog =
                    let names = HashSet<string>(catalogs, comparison)
                    fun (path: string) -> names.Contains path

                let touched =
                    changed
                    |> List.collect (fun change -> change.Path :: Option.toList change.OldPath)
                    |> List.map _.Value
                    |> List.append untracked
                    |> List.distinct
                    |> List.filter (fun path -> isGuarded path || isCatalog path)

                // In no diff, so that nobody would see what is in it.
                let ignored =
                    let names = HashSet<string>(known, comparison)

                    onDisk root known
                    @ (catalogs |> List.filter (fun path -> File.Exists(Path.Combine(root, path))))
                    |> List.distinct
                    |> List.filter (names.Contains >> not)

                // A change of what the link leads to would not be seen.
                let linked =
                    (known |> List.filter isGuarded) @ catalogs
                    |> List.distinct
                    |> List.filter (fun path ->
                        let full = Path.GetFullPath(Path.Combine(root, path))
                        File.Exists full && not (comparison.Equals(Paths.canonicalRoot full, full)))

                let findings =
                    (touched
                     |> List.map (findingFor "the change touches this file, which decides what the gate runs"))
                    @ (ignored
                       |> List.map (findingFor "git ignores this file, which decides what the gate runs"))
                    @ (linked
                       |> List.map (
                           findingFor
                               "this file, which decides what the gate runs, is a link, so changes of its text are not seen"
                       ))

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

/// The result when a person accepted that there is nothing to compare with. The report shows why.
let notChecked (reason: string) : StepResult =
    { failed stepId "" [] with
        Outcome =
            Skipped
                $"the files that decide what the gate runs were not checked: {reason}; accepted with --accept-gate-change"
    }

/// What a person accepted. It stays in the SARIF report, as warnings that fail nothing.
let accepted (result: StepResult) : StepResult =
    { result with
        Findings =
            result.Findings
            |> List.map (fun f ->
                { f with
                    Severity = Severity.Warning
                    Message = f.Message + "; accepted with --accept-gate-change"
                })
    }
