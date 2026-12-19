/// The rules about the shape of a change: where and how large it is (CG050, CG051), and comments that it
/// leaves behind (CG060, CG061). Pure.
module AgentGates.ChangeGuard.ShapeRules

open System
open System.Collections.Generic
open System.Text.RegularExpressions
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.TestRules

/// A finding about the whole change.
let private nowhere = fileLocation ""

// ---- CG050 and CG051 ----

/// Most paths listed by CG050.
let private maxPaths = 20

let private spread (changes: ChangeSet) : TestFinding list =
    if changes.Settings.Scope.IsEmpty then
        []
    else
        let globs = Globs.create changes.Settings.Scope

        let isOutside (file: ChangedFile) =
            not (Globs.isMatch globs file.Change.Path)
            || (match file.Change.Status with
                | Diff.Renamed old -> not (Globs.isWithinLimits old && Globs.isMatch globs old)
                | _ -> false)

        match changes.Files |> List.filter isOutside |> List.map (fun f -> f.Change.Path) with
        | [] -> []
        | outside ->
            let scope = String.Join(", ", changes.Settings.Scope)
            let shown = outside |> List.sort |> List.truncate maxPaths |> String.concat ", "

            let more =
                if outside.Length > maxPaths then
                    $" and {outside.Length - maxPaths} more"
                else
                    ""

            [
                {
                    RuleId = "CG050"
                    Severity = None
                    Location = nowhere
                    Symbol = ""
                    Message =
                        $"diff spread: {outside.Length} of {changes.Files.Length} changed files are outside scope {scope}: {shown}{more}"
                }
            ]

let private size (changes: ChangeSet) : TestFinding list =
    let files = changes.Files.Length

    let lines =
        changes.Files
        |> List.sumBy (fun f -> int64 f.Change.AddedLines.Count + int64 f.Change.RemovedLines.Count)

    let reasons =
        [
            if files > changes.Settings.MaxFiles then
                $"{files} files (limit {changes.Settings.MaxFiles})"
            if lines > int64 changes.Settings.MaxChangedLines then
                $"{lines} changed lines (limit {changes.Settings.MaxChangedLines})"
        ]

    if reasons.IsEmpty then
        []
    else
        [
            {
                RuleId = "CG051"
                Severity = None
                Location = nowhere
                Symbol = ""
                Message = "large change: " + String.Join(" and ", reasons)
            }
        ]

// ---- CG060 ----

let private marker =
    Regex(@"\b(TODO|FIXME|HACK|XXX)\b", RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant)

/// The comments with markers, as constructs that can be new, moved or copied.
let withMarkers (file: ChangedFile) : ChangedFile =
    let path = file.Change.Path

    let add (scan: FileScan) =
        let found =
            [
                for comment in scan.Comments do
                    let m = marker.Match comment.Text

                    if m.Success then
                        let text = Text.normalizeWhitespace (comment.Text.Substring m.Index)

                        {
                            RuleId = "CG060"
                            Location =
                                {
                                    Path = path
                                    StartLine = comment.Line
                                    StartColumn = comment.Column
                                    EndLine = comment.Line
                                    EndColumn = comment.Column + comment.Text.Length
                                }
                            Snippet = text
                            EnclosingSymbol = ""
                            CountOnly = false
                            Message = $"new {m.Value} comment: {Scanning.truncate Scanning.maxExcerpt text}"
                        }
            ]

        if found.IsEmpty then
            scan
        else
            { scan with
                Occurrences = scan.Occurrences @ found
            }

    { file with
        Base = add file.Base
        Head = add file.Head
    }

// ---- CG061 ----

/// Fewest lines in a block, and the part of them that must look like code, in percent.
let private minLines, minPercent = 3, 60

let private codeStart =
    Regex(@"\A(return\b|(let|var|use)!?\s[^=]*=)", RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant)

/// A cheap guess whether the text of a comment is code. The words count only at the start, and `let` and
/// `var` only with a `=`, because they are ordinary words too.
let looksLikeCode (text: string) : bool =
    text.EndsWith ';'
    || text.EndsWith '{'
    || text.EndsWith '}'
    || text.Contains "=>"
    || text.Contains "|>"
    || codeStart.IsMatch text

let private commentedOut (changes: ChangeSet) : TestFinding list =
    let codeLines (scan: FileScan) =
        scan.Comments
        |> Array.filter (fun c -> c.IsWholeLine && not c.IsDocumentation && looksLikeCode c.Text)

    let count (scans: FileScan seq) =
        let counts = Dictionary<string, int>()

        for scan in scans do
            for c in codeLines scan do
                counts[c.Text] <- counts.GetValueOrDefault c.Text + 1

        counts

    let before = changes.Files |> Seq.map (fun f -> f.Base) |> count
    let after = changes.Files |> Seq.map (fun f -> f.Head) |> count
    // Comments that only moved are not new.
    let grew text =
        after.GetValueOrDefault text > before.GetValueOrDefault text

    [
        for file in changes.Files do
            let added =
                file.Head.Comments
                |> Array.filter (fun c ->
                    c.IsWholeLine && not c.IsDocumentation && file.Change.AddedLines.Contains c.Line)

            let mutable start = 0

            for i in 1 .. added.Length do
                if i = added.Length || added[i].Line > added[i - 1].Line + 1 then
                    // Empty comment lines neither count nor end a block.
                    let block = added[start .. i - 1] |> Array.filter (fun c -> c.Text <> "")
                    let code = block |> Array.filter (fun c -> looksLikeCode c.Text)

                    if
                        block.Length >= minLines
                        && code.Length * 100 >= block.Length * minPercent
                        && code |> Array.exists (fun c -> grew c.Text)
                    then
                        let first, last = block[0], block[block.Length - 1]

                        {
                            RuleId = "CG061"
                            Severity = None
                            Location =
                                {
                                    Path = file.Change.Path
                                    StartLine = first.Line
                                    StartColumn = first.Column
                                    EndLine = last.Line
                                    EndColumn = last.Column + last.Text.Length
                                }
                            Symbol = Scanning.truncate Scanning.maxExcerpt code[0].Text
                            Message =
                                $"commented-out code ({block.Length} lines): {Scanning.truncate Scanning.maxExcerpt code[0].Text}"
                        }

                    start <- i
    ]

/// The findings about the shape of the change.
let evaluate (changes: ChangeSet) : TestFinding list =
    spread changes @ size changes @ commentedOut changes
