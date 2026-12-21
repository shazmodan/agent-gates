/// How much of a change the tests run. Pure.
module AgentGates.Gate.DiffCoverage

open System
open System.Collections.Generic
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Gate.Classify

/// The lines of files that can be covered, and whether a test ran them.
type Coverage = Map<string, Map<int, bool>>

/// The coverage of two runs of tests. A line is covered when it is in one of them.
let merge (a: Coverage) (b: Coverage) : Coverage =
    let union combine a b =
        (a, b)
        ||> Map.fold (fun all key value ->
            all
            |> Map.change key (function
                | Some other -> Some(combine other value)
                | None -> Some value))

    union (union (||)) a b

/// The places that a file name in a Cobertura report can mean: it is a full path, or starts at one of the sources.
let candidates (sources: string list) (file: string) : string list =
    let file = file.Replace('\\', '/')

    let isFull =
        file.StartsWith '/'
        || (file.Length > 1 && Char.IsAsciiLetter file[0] && file[1] = ':')

    if isFull || sources.IsEmpty then
        [ file ]
    else
        sources
        |> List.map (fun source -> source.Replace('\\', '/').TrimEnd '/' + "/" + file)
        |> List.distinct

/// Adds reports together. A line is covered when it is in one of them: each test project has a report of its own.
/// `place` gives the file of the repository for a path, or None when it is not there. Only files for which
/// `isWanted` is true are kept.
type Collector(place: string -> string option, isWanted: string -> bool) =
    let files = Dictionary<string, Dictionary<int, bool>>(StringComparer.Ordinal)

    let linesOf (file: string) =
        match files.TryGetValue file with
        | true, lines -> lines
        | _ ->
            let lines = Dictionary<int, bool>()
            files[file] <- lines
            lines

    /// Adds the text of a Cobertura report.
    member _.Add(text: string) : Result<unit, string> =
        let sources = ResizeArray<string>()
        let mutable current: Dictionary<int, bool> option = None
        let mutable problem = None
        let mutable isReport = false

        let fail reason =
            if problem.IsNone then
                problem <- Some reason

        XmlInput.read text (fun reader ->
            match reader.LocalName with
            | "coverage" ->
                isReport <- true
                false
            | "source" ->
                sources.Add(reader.ReadElementContentAsString().Trim())
                true
            | "class" ->
                let name = reader.GetAttribute "filename"

                current <-
                    if String.IsNullOrEmpty name then
                        None
                    else
                        match candidates (List.ofSeq sources) name |> List.choose place |> List.distinct with
                        | [] -> None
                        | [ file ] -> if isWanted file then Some(linesOf file) else None
                        | _ ->
                            // Taking one of them could show a line as covered that is not.
                            fail $"'{name}' can be more than one file"
                            None

                false
            | "line" ->
                match current with
                | None -> ()
                | Some lines ->
                    match Int32.TryParse(reader.GetAttribute "number"), Int64.TryParse(reader.GetAttribute "hits") with
                    | (true, number), (true, hits) when number > 0 ->
                        let before =
                            match lines.TryGetValue number with
                            | true, covered -> covered
                            | _ -> false

                        lines[number] <- before || hits > 0L
                    | _ -> fail "a line has no number or no hits"

                false
            | _ -> false)
        |> Result.bind (fun () ->
            match problem with
            | Some reason -> Error reason
            | None when not isReport -> Error "it is no Cobertura report"
            | None -> Ok())

    /// What was added until now.
    member _.Result: Coverage =
        files
        |> Seq.map (fun file -> file.Key, file.Value |> Seq.map (|KeyValue|) |> Map.ofSeq)
        |> Map.ofSeq

/// The changed lines of a file that can be covered.
type FileCoverage =
    {
        Path: string
        Coverable: int
        Uncovered: int list
    }

/// What the tests run of a change.
type DiffCoverage =
    {
        Files: FileCoverage list
        /// Changed source files that are in no report, such as those of a project without tests.
        WithoutData: string list
    }

    member result.Coverable = result.Files |> List.sumBy _.Coverable

    member result.Covered =
        result.Coverable - (result.Files |> List.sumBy _.Uncovered.Length)

let private isSource (path: string) =
    [ ".cs"; ".fs"; ".vb" ]
    |> List.exists (fun e -> path.EndsWith(e, StringComparison.OrdinalIgnoreCase))

/// Compares the added lines with what the tests ran.
let compute (changes: Changes) (coverage: Coverage) : DiffCoverage =
    let known =
        coverage
        |> Map.toList
        |> List.choose (fun (path, lines) -> addedLines changes path |> Option.map (fun added -> path, added, lines))

    {
        Files =
            known
            |> List.map (fun (path, added, lines) ->
                let changed =
                    lines
                    |> Map.toList
                    |> List.filter (fun (line, _) ->
                        match added with
                        | All -> true
                        | Lines added -> added.Contains line)

                {
                    Path = path
                    Coverable = changed.Length
                    Uncovered = changed |> List.filter (snd >> not) |> List.map fst
                })
            |> List.filter (fun file -> file.Coverable > 0)
        WithoutData =
            let changesWithData =
                known |> List.map (fun (path, _, _) -> path) |> changedNames changes

            changedFiles changes
            |> List.filter (fun path -> isSource path && not (Set.contains path changesWithData))
    }

/// Line numbers as text, with those that follow each other as one range: `42-47, 51`.
let ranges (lines: int list) : string list =
    ([], List.sort lines)
    ||> List.fold (fun found line ->
        match found with
        | (first, last) :: rest when line <= last + 1 -> (first, line) :: rest
        | _ -> (line, line) :: found)
    |> List.rev
    |> List.map (fun (first, last) -> if first = last then string first else $"{first}-{last}")

let private maxFiles = 10
let private maxRanges = 20

let private tool = "gate"

/// The rules of this step.
let rules: Sarif.ReadRule list =
    [
        {
            Id = "GATE030"
            ShortDescription = Some "Changed lines without a test"
            HelpText = Some "Add tests that run these lines and check what they do. Do not lower the threshold."
        }
        {
            Id = "GATE031"
            ShortDescription = Some "Changed file without coverage data"
            HelpText = Some "No test project with coverlet.collector runs the project of this file."
        }
    ]

/// The share as text. Rounded down, so that it never looks like the threshold when it is below it.
let private percentOf (covered: int) (coverable: int) =
    let tenths = int64 covered * 1000L / int64 coverable
    $"{tenths / 10L}.{tenths % 10L} %%"

let private finding rule severity message path : Finding =
    {
        Tool = tool
        RuleId = rule
        Severity = severity
        Message = message
        Location = path |> Option.map fileLocation
        Fingerprint = fingerprint tool rule (path |> Option.defaultValue "") "" ""
        Properties = Map.empty
    }

/// One error when less than `threshold` percent of the changed lines are covered, and a note for each file that
/// nothing is known about.
let toFindings (threshold: int) (result: DiffCoverage) : Finding list =
    let isEnough =
        int64 result.Covered * 100L >= int64 threshold * int64 result.Coverable

    let regression () =
        let files =
            result.Files
            |> List.filter (fun file -> not file.Uncovered.IsEmpty)
            |> List.sortBy (fun file -> -file.Uncovered.Length, file.Path)

        let describe (file: FileCoverage) =
            let all = ranges file.Uncovered
            let more = if all.Length > maxRanges then ", ..." else ""
            let shown = all |> List.truncate maxRanges |> String.concat ", "
            $"{file.Path}: {shown}{more}"

        let more =
            if files.Length > maxFiles then
                $"; and {files.Length - maxFiles} more files"
            else
                ""

        let list =
            files |> List.truncate maxFiles |> List.map describe |> String.concat "; "

        let percent = percentOf result.Covered result.Coverable

        finding
            "GATE030"
            Severity.Error
            $"tests run {percent} of the changed lines ({result.Covered} of {result.Coverable}), and {threshold} %% are needed; not run: {list}{more}"
            None

    [
        if not isEnough then
            regression ()

        for path in result.WithoutData do
            finding
                "GATE031"
                Severity.Note
                "no coverage data for this file, so its changed lines are not counted"
                (Some path)
    ]
