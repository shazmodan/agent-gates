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
type Changes = Map<string, AddedLines>

/// The changes from the diff of the tracked files and the names of the untracked ones.
let changesOf (diff: Diff.FileChange list) (untracked: string list) : Changes =
    let tracked =
        diff
        |> List.choose (fun change ->
            match change.Status with
            | Diff.Deleted -> None
            | Diff.Added -> Some(change.Path, All)
            | Diff.Modified
            | Diff.Renamed _ -> Some(change.Path, Lines change.AddedLines))

    tracked @ (untracked |> List.map (fun path -> path, All)) |> Map.ofList

/// Without a baseline: new is what starts on an added line. A finding about a file as a whole is new when the
/// change touches the file. One without a place cannot be told apart, and counts as old.
let byLines (changes: Changes) (finding: Finding) : FindingClass =
    match finding.Location with
    | None -> Legacy
    | Some location ->
        match changes.TryFind location.Path with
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
