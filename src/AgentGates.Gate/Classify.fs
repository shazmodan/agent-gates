/// Tells what a change brought from what was there. Pure.
module AgentGates.Gate.Classify

open AgentGates.Core
open AgentGates.Core.Findings

/// What a finding means for the change.
type FindingClass =
    /// The change brought it.
    | New
    /// It was there before.
    | Legacy

/// The lines of a file that the change added.
type AddedLines =
    | All
    | Lines of Set<int>

/// The changed files.
type Changes =
    private
        {
            IgnoreCase: bool
            /// By the name for comparing, with the name that git has.
            Files: Map<string, string * AddedLines>
        }

let private keyOf (ignoreCase: bool) (path: string) =
    if ignoreCase then path.ToUpperInvariant() else path

/// The changes from the diff of the tracked files and the names of the untracked ones. `ignoreCase` is for
/// systems where names that differ in case only mean one file: a tool may not write a name as git does.
let changesOf (ignoreCase: bool) (diff: Diff.FileChange list) (untracked: string list) : Changes =
    let tracked =
        diff
        |> List.choose (fun change ->
            match change.Status with
            | Diff.Deleted -> None
            | Diff.Added -> Some(change.Path, All)
            | Diff.Modified
            | Diff.Renamed _ -> Some(change.Path, Lines change.AddedLines))

    let union a b =
        match a, b with
        | Lines a, Lines b -> Lines(Set.union a b)
        | All, _
        | _, All -> All

    {
        IgnoreCase = ignoreCase
        Files =
            tracked @ (untracked |> List.map (fun path -> path, All))
            |> List.groupBy (fst >> keyOf ignoreCase)
            |> List.map (fun (key, files) -> key, (fst files.Head, files |> List.map snd |> List.reduce union))
            |> Map.ofList
    }

/// The names of the changed files that still exist.
let changedFiles (changes: Changes) : string list =
    changes.Files |> Map.toList |> List.map (snd >> fst)

/// The added lines of a file, when it changed.
let addedLines (changes: Changes) (path: string) : AddedLines option =
    changes.Files.TryFind(keyOf changes.IgnoreCase path) |> Option.map snd

/// The names that git has for changed files, from names that another tool gave.
let changedNames (changes: Changes) (paths: string list) : Set<string> =
    paths
    |> List.choose (fun path -> changes.Files.TryFind(keyOf changes.IgnoreCase path) |> Option.map fst)
    |> set

/// Without a baseline: new is what starts on an added line. A finding about a file as a whole is new when the
/// change touches the file. One without a place cannot be told apart, and counts as old.
let byLines (changes: Changes) (finding: Finding) : FindingClass =
    match finding.Location with
    | None -> Legacy
    | Some location ->
        match addedLines changes location.Path with
        | None -> Legacy
        | Some All -> New
        | Some(Lines _) when location.StartLine = 0 -> New
        | Some(Lines lines) -> if lines.Contains location.StartLine then New else Legacy

/// Whether a finding fails the gate. A note is for information.
let isRegression (findingClass: FindingClass) (finding: Finding) : bool =
    match findingClass, finding.Severity with
    | Legacy, _
    | New, Severity.Note -> false
    | New, Severity.Error
    | New, Severity.Warning -> true
