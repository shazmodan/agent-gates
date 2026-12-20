/// The rules about analyzer configuration (CG004) and the files that configure the gates (CG090–CG092).
/// Pure.
module AgentGates.ChangeGuard.ConfigRules

open System
open System.Collections.Generic
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.TestRules

let private oldPath (change: Diff.FileChange) =
    match change.Status with
    | Diff.Renamed old -> old
    | _ -> change.Path

let private directoryOf (path: string) =
    path.Substring(0, path.LastIndexOf '/' + 1)

// ---- CG004 ----

/// How strict a severity is. None for `default` and for what the compiler does not know.
let private rank (severity: string) =
    match severity with
    | "none" -> Some 0
    | "silent"
    | "hidden" -> Some 1
    | "suggestion"
    | "info" -> Some 2
    | "warning" -> Some 3
    | "error" -> Some 4
    | _ -> None

/// What a key is about.
type private Kind =
    /// The severity of one diagnostic.
    | One
    /// The severity of all diagnostics, or of a category.
    | Bulk
    /// `generated_code`, which turns most analyzers off.
    | Generated

let private kindOf (key: string) : Kind option =
    let isSeverity = key.EndsWith(".severity", StringComparison.Ordinal)

    if isSeverity && key.StartsWith("dotnet_diagnostic.", StringComparison.Ordinal) then
        Some One
    elif
        isSeverity
        && key.StartsWith("dotnet_analyzer_diagnostic.", StringComparison.Ordinal)
    then
        Some Bulk
    elif key = "generated_code" then
        Some Generated
    else
        None

/// Sections for every C# and F# file.
let private isWide (section: string) =
    section = ""
    || List.contains
        section
        [
            "*"
            "**"
            "**/*"
            "*.*"
            "*.cs"
            "**.cs"
            "**/*.cs"
            "*.{cs,vb}"
            "*.{cs,fs}"
        ]

/// The setting of each key in each section: the last one counts.
let private settingsOf (contents: FileContents) : Dictionary<struct (string * string), ConfigEntry> =
    let settings = Dictionary()

    match contents with
    | EditorConfig entries ->
        for e in entries do
            if (kindOf e.Key).IsSome then
                settings[struct (e.Section, e.Key)] <- e
    | _ -> ()

    settings

let private analyzerConfigs (changes: ChangeSet) : TestFinding list =
    let files =
        changes.Files
        |> List.map (fun f -> f, settingsOf f.Base.Contents, settingsOf f.Head.Contents)
        |> List.filter (fun (_, before, after) -> before.Count > 0 || after.Count > 0)

    // Settings that a file no longer has, for telling moves: key, value, directory and section. The
    // section is None for one that holds for every file.
    let lost = HashSet<struct (string * string * string * string option)>()

    for file, before, after in files do
        let directory = directoryOf (oldPath file.Change)

        for KeyValue(struct (section, key), e) in before do
            match after.TryGetValue(struct (section, key)) with
            | true, now when now.Value = e.Value -> ()
            | _ ->
                let section = if isWide section then None else Some section
                lost.Add(struct (key, e.Value, directory, section)) |> ignore

    /// Whether the same setting applied to these files before, from here or from a directory above.
    let wasMoved path (e: ConfigEntry) =
        Compilation.directoriesAbove path
        |> List.exists (fun directory ->
            lost.Contains(struct (e.Key, e.Value, directory, None))
            || lost.Contains(struct (e.Key, e.Value, directory, Some e.Section)))

    // Settings that a file has now, in the same form.
    let gained = HashSet<struct (string * string * string * string option)>()

    for file, _, after in files do
        for KeyValue(struct (section, key), e) in after do
            let section = if isWide section then None else Some section

            gained.Add(struct (key, e.Value, directoryOf file.Change.Path, section))
            |> ignore

    /// Whether the same setting applies to these files now, from here or from a directory above.
    let isRaisedElsewhere (file: ChangedFile) (e: ConfigEntry) =
        Compilation.directoriesAbove (oldPath file.Change)
        |> List.exists (fun directory ->
            gained.Contains(struct (e.Key, e.Value, directory, None))
            || gained.Contains(struct (e.Key, e.Value, directory, Some e.Section)))

    [
        for file, before, after in files do
            for KeyValue(struct (section, key), e) in after do
                let was =
                    match before.TryGetValue(struct (section, key)) with
                    | true, old -> Some old.Value
                    | _ -> None

                let isChanged = was <> Some e.Value
                let level, oldLevel = rank e.Value, Option.bind rank was

                let isLower =
                    match level, oldLevel with
                    | Some now, Some old -> now < old
                    | Some _, None -> true
                    | None, _ -> false

                let isOff = level |> Option.exists (fun l -> l <= 2)

                let severity =
                    match kindOf e.Key with
                    | Some One when isLower && isOff -> Some None
                    | Some Bulk when isLower && (isOff || oldLevel.IsSome) -> Some None
                    | Some Generated when isChanged && e.Value = "true" -> Some(Some Severity.Warning)
                    | _ -> None

                match severity with
                | Some severity when not (wasMoved file.Change.Path e) ->
                    let where =
                        if section = "" then
                            ""
                        else
                            $" in [{Scanning.truncate Scanning.maxExcerpt section}]"

                    let change =
                        match was with
                        | Some old -> $" (was {Scanning.truncate 40 old})"
                        | None -> ""

                    {
                        RuleId = "CG004"
                        Severity = severity
                        Location = e.Location
                        Symbol = Scanning.boundSymbol $"[{section}] {e.Key}"
                        Message =
                            $"analysis switched off or lowered{where}: {Scanning.truncate Scanning.maxExcerpt e.Key} = {e.Value}{change}"
                    }
                | _ -> ()

        // A severity that was raised and is reset, or not set any more. What the analyzer does by itself is
        // not known.
        for file, before, after in files do
            let gone =
                [
                    for KeyValue(struct (section, key), e) in before do
                        let isRaised = rank e.Value |> Option.exists (fun level -> level >= 3)

                        let isSet =
                            match after.TryGetValue(struct (section, key)) with
                            | true, now -> (rank now.Value).IsSome
                            | _ -> false

                        if isRaised && not isSet && not (isRaisedElsewhere file e) then
                            $"{Scanning.truncate Scanning.maxExcerpt key} = {e.Value}"
                ]
                |> List.sort

            if not gone.IsEmpty then
                let shown = gone |> List.truncate 20 |> String.concat ", "

                let more =
                    if gone.Length > 20 then
                        $" and {gone.Length - 20} more"
                    else
                        ""

                {
                    RuleId = "CG004"
                    Severity = Some Severity.Warning
                    Location = fileLocation file.Change.Path
                    Symbol = "no longer raised"
                    Message = $"severity is reset or no longer set: {shown}{more}"
                }

        // `root = true` keeps the files in the directories above from applying.
        for file in changes.Files do
            let rootOf contents =
                match contents with
                | EditorConfig entries ->
                    entries
                    |> List.tryFind (fun e -> e.Section = "" && e.Key = "root" && e.Value = "true")
                | _ -> None

            match rootOf file.Base.Contents, rootOf file.Head.Contents with
            | None, Some e ->
                let path = file.Change.Path

                if
                    changes.Projects.EditorConfigs
                    |> List.exists (fun other ->
                        directoryOf other <> directoryOf path
                        && path.StartsWith(directoryOf other, StringComparison.Ordinal))
                then
                    {
                        RuleId = "CG004"
                        Severity = Some Severity.Warning
                        Location = e.Location
                        Symbol = "root"
                        Message = "root = true keeps the .editorconfig files above from applying here"
                    }
            | _ -> ()
    ]

// ---- CG090–CG092 ----

/// The rule for a changed path, if it configures a gate.
let private gateFile (configPath: string) (path: string) : (string * string) option =
    let is name =
        path.Equals(name, StringComparison.OrdinalIgnoreCase)

    if is ".changeguard.json" || (configPath <> "" && is configPath) then
        Some("CG090", "configuration of change-guard")
    elif is "gate.json" then
        Some("CG091", "configuration of the gate")
    elif path.StartsWith(".github/workflows/", StringComparison.OrdinalIgnoreCase) then
        Some("CG092", "CI workflow")
    else
        None

let private gateFiles (changes: ChangeSet) : TestFinding list =
    let config = changes.Settings.ConfigPath

    [
        for file in changes.Files do
            let path, old = file.Change.Path, oldPath file.Change

            let what =
                match file.Change.Status with
                | Diff.Added -> "added"
                | Diff.Deleted -> "deleted"
                | Diff.Modified -> "changed"
                | Diff.Renamed _ -> $"renamed from {old}"

            for rule, title in [ gateFile config old; gateFile config path ] |> List.choose id |> List.distinct do
                // Never depends on what the file says.
                if not (rule = "CG090" && changes.Settings.AcceptConfigChange) then
                    {
                        RuleId = rule
                        Severity = None
                        Location = fileLocation path
                        Symbol = ""
                        Message = $"{title} {what}"
                    }
    ]

/// The findings about configuration files.
let evaluate (changes: ChangeSet) : TestFinding list =
    analyzerConfigs changes @ gateFiles changes
