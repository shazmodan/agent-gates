/// Tells what a change brought from what was there. Pure.
module AgentGates.Gate.Classify

open System
open System.Globalization
open AgentGates.Core
open AgentGates.Core.Findings

/// What a finding means for the change.
type FindingClass =
    /// The change brought it.
    | New
    /// It was there before, but not as bad.
    | Worsened
    /// It was there before.
    | Legacy
    /// It was there before, and is gone.
    | Fixed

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
            /// New names, by the old ones for comparing.
            Renames: Map<string, string>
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
            // Git gives no lines for it. The change decides what git takes for binary (`.gitattributes`).
            | _ when change.IsBinary -> Some(change.Path, All)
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
        Renames =
            diff
            |> List.choose (fun change ->
                match change.Status with
                | Diff.Renamed old -> Some(keyOf ignoreCase old, change.Path)
                | Diff.Added
                | Diff.Modified
                | Diff.Deleted -> None)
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

/// A finding of the base as it would be after the files of the change got new names. One with a fingerprint of the
/// tool that found it stays as it is, because nobody knows how that is made.
let followRename (root: string) (changes: Changes) (finding: Finding) : Finding =
    match finding.Location with
    | Some location when finding.Fingerprint = SarifInput.ownFingerprint root finding ->
        match changes.Renames.TryFind(keyOf changes.IgnoreCase location.Path) with
        | Some path ->
            let moved =
                { finding with
                    Location = Some { location with Path = path }
                }

            { moved with
                Fingerprint = SarifInput.ownFingerprint root moved
            }
        | None -> finding
    | _ -> finding

/// How bad a finding with a measured value is; more is worse. None for other findings.
let private badness (finding: Finding) : float option =
    match finding.Properties.TryFind "metric.value", finding.Properties.TryFind "metric.direction" with
    | Some value, Some direction ->
        match Double.TryParse(value, NumberStyles.Float, CultureInfo.InvariantCulture), direction with
        | (true, value), "higher-is-worse" when Double.IsFinite value -> Some value
        | (true, value), "lower-is-worse" when Double.IsFinite value -> Some -value
        | _ -> None
    | _ -> None

/// Compares with the findings of the base. Equal ones are counted: a second one in the same file is new. Then the
/// ones on changed lines are taken for the new ones, because nothing else tells them apart.
let byBaseline (changes: Changes) (before: Finding list) (now: Finding list) : (Finding * FindingClass) list =
    let keyOf (finding: Finding) =
        finding.Tool, finding.RuleId, finding.Fingerprint

    // The worst first on both sides, so that each is compared with the one that it most likely was.
    let rank (finding: Finding) =
        badness finding |> Option.map (~-) |> Option.defaultValue 0.0

    let before = before |> List.groupBy keyOf |> Map.ofList

    let compare (old: Finding) (finding: Finding) =
        match badness old, badness finding with
        | Some was, Some is when is > was ->
            let value = old.Properties["metric.value"]

            { finding with
                Message = $"{finding.Message} (was {value} on the base)"
            },
            Worsened
        | _ -> finding, Legacy

    let groups = now |> List.groupBy keyOf

    let present =
        groups
        |> List.collect (fun (key, findings) ->
            let old =
                before.TryFind key |> Option.defaultValue [] |> List.sortBy rank |> Array.ofList

            findings
            |> List.sortBy (fun f -> rank f, (if byLines changes f = New then 1 else 0))
            |> List.mapi (fun i finding ->
                if i < old.Length then
                    compare old[i] finding
                else
                    finding, New))

    let counts =
        groups |> List.map (fun (key, findings) -> key, findings.Length) |> Map.ofList

    let gone =
        before
        |> Map.toList
        |> List.collect (fun (key, findings) ->
            let left = counts.TryFind key |> Option.defaultValue 0
            findings |> List.sortBy rank |> List.skip (min findings.Length left))
        |> List.map (fun finding -> finding, Fixed)

    present @ gone

/// Whether a finding fails the gate. A note is for information.
let isRegression (findingClass: FindingClass) (finding: Finding) : bool =
    match findingClass, finding.Severity with
    | (Legacy | Fixed), _
    | (New | Worsened), Severity.Note -> false
    | (New | Worsened), (Severity.Error | Severity.Warning) -> true
