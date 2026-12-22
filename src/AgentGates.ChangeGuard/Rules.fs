/// Pure rule evaluation: a change set to findings.
module AgentGates.ChangeGuard.Rules

open System
open System.Collections.Generic
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.Settings

/// The tool name in findings.
let toolName = "change-guard"

/// A rule's ID and default severity.
type Rule = { Id: string; Severity: Severity }

/// Every implemented rule.
let all: Rule list =
    [
        {
            Id = "CG000"
            Severity = Severity.Error
        }
        {
            Id = "CG001"
            Severity = Severity.Error
        }
        {
            Id = "CG002"
            Severity = Severity.Error
        }
        {
            Id = "CG003"
            Severity = Severity.Error
        }
        {
            Id = "CG004"
            Severity = Severity.Error
        }
        {
            Id = "CG005"
            Severity = Severity.Warning
        }
        {
            Id = "CG010"
            Severity = Severity.Warning
        }
        {
            Id = "CG011"
            Severity = Severity.Warning
        }
        {
            Id = "CG012"
            Severity = Severity.Error
        }
        {
            Id = "CG013"
            Severity = Severity.Error
        }
        {
            Id = "CG014"
            Severity = Severity.Error
        }
        {
            Id = "CG015"
            Severity = Severity.Warning
        }
        {
            Id = "CG020"
            Severity = Severity.Error
        }
        {
            Id = "CG021"
            Severity = Severity.Warning
        }
        {
            Id = "CG022"
            Severity = Severity.Warning
        }
        {
            Id = "CG023"
            Severity = Severity.Note
        }
        {
            Id = "CG024"
            Severity = Severity.Warning
        }
        {
            Id = "CG025"
            Severity = Severity.Error
        }
        {
            Id = "CG030"
            Severity = Severity.Error
        }
        {
            Id = "CG031"
            Severity = Severity.Error
        }
        {
            Id = "CG032"
            Severity = Severity.Error
        }
        {
            Id = "CG033"
            Severity = Severity.Warning
        }
        {
            Id = "CG034"
            Severity = Severity.Error
        }
        {
            Id = "CG035"
            Severity = Severity.Error
        }
        {
            Id = "CG036"
            Severity = Severity.Warning
        }
        {
            Id = "CG040"
            Severity = Severity.Warning
        }
        {
            Id = "CG041"
            Severity = Severity.Warning
        }
        {
            Id = "CG042"
            Severity = Severity.Warning
        }
        {
            Id = "CG050"
            Severity = Severity.Warning
        }
        {
            Id = "CG051"
            Severity = Severity.Warning
        }
        {
            Id = "CG060"
            Severity = Severity.Note
        }
        {
            Id = "CG061"
            Severity = Severity.Warning
        }
        {
            Id = "CG090"
            Severity = Severity.Error
        }
        {
            Id = "CG091"
            Severity = Severity.Error
        }
        {
            Id = "CG092"
            Severity = Severity.Warning
        }
    ]

let private severities = all |> List.map (fun r -> r.Id, r.Severity) |> Map.ofList

/// Rules whose construct can appear by only deleting lines: removing the body of a catch block
/// leaves an empty one, but no added line.
let private createdByDeletion = set [ "CG014" ]

let private hasExtension (path: string) (extension: string) =
    path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)

/// The scanner for a path, if its file type is supported.
let scannerFor (options: ScanOptions) (path: string) : Scanner option =
    if hasExtension path ".cs" then
        Some (CSharpScan.limitedFor options).Scan
    elif List.exists (hasExtension path) [ ".fs"; ".fsi"; ".fsx" ] then
        Some (FSharpScan.limitedFor options).Scan
    elif MsBuildScan.isMsBuild path then
        Some MsBuildScan.scan
    elif MsBuildScan.isSolution path then
        Some MsBuildScan.scanSolution
    elif MsBuildScan.isOptions path then
        Some MsBuildScan.scanOptions
    elif MsBuildScan.isFilter path then
        Some MsBuildScan.scanFilter
    elif MsBuildScan.isRunSettings path then
        Some MsBuildScan.scanRunSettings
    elif MsBuildScan.isGlobalJson path then
        Some MsBuildScan.scanGlobalJson
    elif EditorConfigScan.isConfig path then
        Some EditorConfigScan.scan
    else
        None

/// Whether a path has the extension of a source file or of a project, so that it can hold or run tests.
let private isCode (path: string) =
    List.exists (hasExtension path) [ ".cs"; ".fs"; ".fsi"; ".fsx"; "proj" ]

/// How many items of a sorted array are at most `value`.
let private countUpTo (value: int) (sorted: int array) =
    match Array.BinarySearch(sorted, value) with
    | i when i >= 0 -> i + 1
    | i -> ~~~i

/// Maps the number of an unchanged head line to its base line.
let private baseLineOf (change: Diff.FileChange) : int -> int =
    let added = Set.toArray change.AddedLines
    // For the i-th removed line r (from 0), r - i - 1 unchanged base lines come before it.
    let unchangedBefore =
        Set.toArray change.RemovedLines |> Array.mapi (fun i r -> r - i - 1)

    fun headLine ->
        // This is the n-th unchanged line, in both versions.
        let n = headLine - countUpTo headLine added
        // Every removed line with fewer than n unchanged lines before it comes earlier.
        let mutable low = 0
        let mutable high = unchangedBefore.Length

        while low < high do
            let mid = low + (high - low) / 2

            if unchangedBefore[mid] < n then
                low <- mid + 1
            else
                high <- mid

        n + low

let private countBySnippet (scans: FileScan seq) =
    let counts = Dictionary<struct (string * string), int>()

    for scan in scans do
        for o in scan.Occurrences do
            let key = struct (o.RuleId, o.Snippet)
            counts[key] <- counts.GetValueOrDefault key + 1

    counts

let private toFinding (o: Occurrence) : Finding =
    {
        Tool = toolName
        RuleId = o.RuleId
        Severity = severities[o.RuleId]
        Message = o.Message
        Location = Some o.Location
        Fingerprint = fingerprint toolName o.RuleId o.Location.Path o.EnclosingSymbol o.Snippet
        Properties = Map [ "enclosingSymbol", o.EnclosingSymbol; "snippet", o.Snippet ]
    }

/// `ordinal` counts the findings with the same rule, path and symbol, from 0.
let private toTestFinding (ordinal: int) (f: TestRules.TestFinding) : Finding =
    {
        Tool = toolName
        RuleId = f.RuleId
        Severity = Option.defaultValue severities[f.RuleId] f.Severity
        Message = f.Message
        Location = if f.Location.Path = "" then None else Some f.Location
        Fingerprint =
            fingerprint toolName f.RuleId f.Location.Path f.Symbol (if ordinal = 0 then "" else $"#{ordinal + 1}")
        Properties = Map [ "enclosingSymbol", f.Symbol ]
    }

/// Several tests can have the same identity. Their findings are numbered in source order, so that
/// fingerprints differ and do not depend on line numbers.
let private toTestFindings (findings: TestRules.TestFinding list) : Finding list =
    findings
    |> List.groupBy (fun f -> struct (f.RuleId, f.Location.Path, f.Symbol))
    |> List.collect (fun (_, group) ->
        group
        |> List.sortBy (fun f -> f.Location.StartLine, f.Location.StartColumn, f.Message)
        |> List.mapi toTestFinding)

/// A file the tool could not check must not pass: the change could hide anything in it. It is an
/// error even when the base version could not be scanned either. A file that is not valid source
/// code is only a note, because it does not compile.
let private skippedFinding (file: ChangedFile) : Finding option =
    let skipped =
        match file.Head.Skipped, file.Base.Skipped with
        | Some reason, _ -> Some(Severity.Error, reason)
        | None, Some reason -> Some(Severity.Note, $"base version: {reason}")
        | None, None ->
            match file.Head.Invalid, file.Base.Invalid with
            | Some reason, _ -> Some(Severity.Note, reason)
            | None, Some reason -> Some(Severity.Note, $"base version: {reason}")
            | None, None -> None

    skipped
    |> Option.map (fun (severity, reason) ->
        {
            Tool = toolName
            RuleId = "CG000"
            Severity = severity
            Message = reason
            Location = Some(fileLocation file.Change.Path)
            Fingerprint = fingerprint toolName "CG000" file.Change.Path "" reason
            Properties = Map.empty
        })

/// A note when tests are not compared because of where they are: the gate must not look at nothing
/// without saying so. A warning when tests were removed or weakened.
let private uncheckedFinding (weakened: Map<string, string list>) (file: ChangedFile) : Finding option =
    if file.Base.HasUncheckedTests || file.Head.HasUncheckedTests then
        let severity, message =
            match weakened.TryFind file.Change.Path with
            | Some tests ->
                let shown = tests |> List.truncate 10 |> String.concat ", "

                let more =
                    if tests.Length > 10 then
                        $" and {tests.Length - 10} more"
                    else
                        ""

                Severity.Warning, $"has tests, but is not in a test project; removed or weakened there: {shown}{more}"
            | None -> Severity.Note, "has tests, but is not in a test project: changes to its tests are not checked"

        Some
            {
                Tool = toolName
                RuleId = "CG000"
                Severity = severity
                Message = message
                Location = Some(fileLocation file.Change.Path)
                Fingerprint = fingerprint toolName "CG000" file.Change.Path "" message
                Properties = Map.empty
            }
    else
        None

/// The new occurrences in one file. An occurrence is new when it lies on an added line, or only appeared, and its
/// snippet occurs more often in all changed files together than before, so moved code is not new.
let private newOccurrences (grew: Occurrence -> bool) (file: ChangedFile) : Occurrence list =
    let baseLine = lazy (baseLineOf file.Change)

    let inBase =
        lazy
            (file.Base.Occurrences
             |> Seq.map (fun o -> struct (o.RuleId, o.Location.StartLine, o.Snippet))
             |> HashSet)

    let isOnAddedLine = touchesAddedLine file.Change

    // Another line can make a comment silence F# analyzers, such as the end of a region. When the base was not read
    // completely, nothing says that the comment is new.
    let isActivated (o: Occurrence) =
        FSharpScan.isAnalyzerComment o
        && file.Base.Skipped.IsNone
        && file.Base.Invalid.IsNone

    let appeared (o: Occurrence) =
        (createdByDeletion.Contains o.RuleId || isActivated o)
        && not (inBase.Value.Contains(struct (o.RuleId, baseLine.Value o.Location.StartLine, o.Snippet)))

    file.Head.Occurrences
    |> List.filter (fun o -> not o.CountOnly && grew o && (isOnAddedLine o.Location || appeared o))

/// Findings are sorted by severity, then by path and position.
let sort (findings: Finding list) : Finding list =
    findings
    |> List.sortBy (fun f ->
        let rank =
            match f.Severity with
            | Severity.Error -> 0
            | Severity.Warning -> 1
            | Severity.Note -> 2

        let path, line, column =
            match f.Location with
            | Some l -> l.Path, l.StartLine, l.StartColumn
            | None -> "", 0, 0

        rank, path, line, column, f.RuleId)

/// Evaluates every rule. The findings are sorted.
let evaluate (changes: ChangeSet) : Finding list =
    let weakened = TestRules.weakenedOutside changes.Files

    let changes =
        { changes with
            Files = changes.Files |> List.map ShapeRules.withMarkers
        }

    let baseCounts = changes.Files |> Seq.map (fun f -> f.Base) |> countBySnippet
    let headCounts = changes.Files |> Seq.map (fun f -> f.Head) |> countBySnippet

    let grew (o: Occurrence) =
        let key = struct (o.RuleId, o.Snippet)
        headCounts[key] > baseCounts.GetValueOrDefault key

    changes.Files
    |> List.collect (fun file ->
        (newOccurrences grew file |> List.map toFinding)
        @ Option.toList (skippedFinding file)
        @ Option.toList (uncheckedFinding weakened file))
    |> List.append (
        TestRules.evaluate isCode changes
        @ ProjectRules.evaluate changes
        @ ConfigRules.evaluate changes
        @ ShapeRules.evaluate changes
        |> toTestFindings
    )
    |> sort
