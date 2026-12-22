/// Runs Stryker.NET on the changed C# files of a project (ADR-037).
module AgentGates.Gate.StrykerStep

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Text.RegularExpressions
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Core.Process
open AgentGates.Gate.Config
open AgentGates.Gate.Step

/// Largest output that is kept, in bytes.
let private maxOutput = 20 * 1024 * 1024

let private reportName = "stryker"

/// Where Stryker writes its report, in the directory of the step.
let private reportFile = $"reports/{reportName}.json"

/// The rules: no test notices a change, no test reaches it, the score is too low, and code that was left out.
let private survived, private notReached, private tooLow, private hidden =
    "STK001", "STK002", "STK003", "STK004"

/// The program and first arguments of the installed tool.
let installed: string * string list = "dotnet", [ Tools.stryker.Command ]

/// A pattern of Stryker for a path. It has no way to escape a character, so those with a meaning stand for any one.
/// What else that matches is left out again when the report is read.
let private patternOf (path: string) =
    Regex.Replace(path, @"[*?\[\]{}!\\]", "?")

/// Everything that the change could set in a configuration of its own is set here, or has the default of Stryker.
let private configOf (root: string) (mutation: Mutation) (files: string list) : string =
    let full (path: string) =
        Path.GetFullPath(Path.Combine(root, path))

    JsonSerializer.Serialize(
        dict
            [
                "stryker-config",
                dict
                    [
                        "project", box (Path.GetFileName mutation.Project)
                        "test-projects", box (mutation.Tests |> List.map full |> Array.ofList)
                        "mutate", box (files |> List.map patternOf |> Array.ofList)
                        "reporters", box [| "json" |]
                        "report-file-name", box reportName
                        // The gate judges the score.
                        "thresholds", box (dict [ "high", 100; "low", 0; "break", 0 ])
                    ]
            ]
    )

/// What the tests did with a mutant.
type private Outcome =
    | Noticed
    | Unnoticed
    | Unreached
    /// A comment or an attribute in the code told Stryker to leave it out.
    | Hidden of reason: string

/// The reason that Stryker gives when it tests the mutants in a block instead of the block.
let private coveredBlock = "Removed by block already covered filter"

/// None for a mutant that says nothing about the tests. The text after a comment that disables Stryker is a reason too,
/// so its own reason is only believed (`isGenuine`) when the file does not have it.
let private outcomeOf (isGenuine: bool) (mutant: JsonElement) : Outcome option =
    let text (name: string) =
        match mutant.TryGetProperty name with
        | true, value when value.ValueKind = JsonValueKind.String -> value.GetString()
        | _ -> ""

    match text "status" with
    | "Killed"
    | "Timeout" -> Some Noticed
    | "Survived" -> Some Unnoticed
    | "NoCoverage" -> Some Unreached
    | "CompileError" -> None
    | "Ignored" ->
        match text "statusReason" with
        | reason when isGenuine && reason = coveredBlock -> None
        | reason -> Some(Hidden reason)
    | other -> invalidOp $"it has a mutant with the status '{other}'"

/// Lines and columns, from 1.
type private Place =
    {
        Line: int
        Column: int
        EndLine: int
        EndColumn: int
    }

let private placeOf (mutant: JsonElement) : Place =
    let location = mutant.GetProperty "location"

    let read (name: string) =
        let position = location.GetProperty name
        position.GetProperty("line").GetInt32(), position.GetProperty("column").GetInt32()

    let line, column = read "start"
    let endLine, endColumn = read "end"

    {
        Line = line
        Column = column
        EndLine = endLine
        EndColumn = endColumn
    }

/// Most characters of code that are looked at for a message.
let private maxCode = 200

/// The code at a place, on one line. None when it is not there.
let private codeAt (lines: string array) (place: Place) : string option =
    let part (line: string) start length =
        line.Substring(start, min maxCode (max 0 (min length (line.Length - start))))

    if
        place.Line < 1
        || place.EndLine > lines.Length
        || place.Line > place.EndLine
        || place.Column < 1
        || place.EndColumn < 1
    then
        None
    else
        let first = lines[place.Line - 1]
        let start = min (place.Column - 1) first.Length

        if place.Line < place.EndLine then
            Some(part first start first.Length + " …")
        else
            Some(part first start (place.EndColumn - 1 - start))

let private quote (code: string) =
    Text.shorten 100 (Text.normalizeWhitespace (code.Substring(0, min maxCode code.Length)))

/// The line numbers of the compiler, and so of Stryker, are other ones than those of git after what ends a line only for
/// the compiler, and after a directive that sets them. That is also seen where it is none, such as in a string.
let private otherLines =
    Regex(@"\r(?!\n)|[\u0085\u2028\u2029]", RegexOptions.CultureInvariant)

let private lineDirective =
    Regex(@"#[\s\u001A]*line\b", RegexOptions.CultureInvariant)

let private lineEnd =
    Regex(@"\r\n|[\r\n\u0085\u2028\u2029]", RegexOptions.CultureInvariant)

let private directive =
    Regex(@"^[\s\u001A]*#[\s\u001A]*(if|elif|else|endif)\b", RegexOptions.CultureInvariant)

/// Without the characters that nobody sees, which can be before a directive. Not for looking at the ends of lines: two
/// that such a character keeps apart would become one.
let private withoutFormatting (text: string) : string =
    let isFormatting (c: char) =
        c > '\127' && Char.GetUnicodeCategory c = Globalization.UnicodeCategory.Format

    if text |> Seq.exists isFormatting then
        text |> String.filter (isFormatting >> not)
    else
        text

/// The first and last line of each part of the code that depends on a symbol: from one directive to the next.
/// What looks like a directive in a comment or a string can only add parts. It can also make the depth too low, but not
/// in code that is left out, where the compiler sees no comments, and each branch starts with a depth of 1 or more.
let private conditionalParts (lines: string array) : (int * int) list =
    let mutable depth = 0
    let mutable start = 1

    [
        for index in 0 .. lines.Length - 1 do
            // Most lines have none.
            let found =
                if lines[index].Contains '#' then
                    directive.Match(lines[index]).Groups[1].Value
                else
                    ""

            if found <> "" then
                if depth > 0 && start <= index then
                    start, index

                start <- index + 2

                depth <-
                    match found with
                    | "if" -> depth + 1
                    | "endif" -> max 0 (depth - 1)
                    | _ -> max 1 depth

        // Without an end when something else looked like a directive.
        if depth > 0 && start <= lines.Length then
            start, lines.Length
    ]

/// Whether one of the numbers, which are sorted, is from `first` to `last`.
let private hasBetween (first: int) (last: int) (sorted: int array) : bool =
    let index = Array.BinarySearch(sorted, first)
    let index = if index < 0 then ~~~index else index
    index < sorted.Length && sorted[index] <= last

let private finding rule severity path line column message : Finding =
    {
        Tool = "stryker"
        RuleId = rule
        Severity = severity
        Message = message
        Location =
            path
            |> Option.map (fun path ->
                {
                    Path = path
                    StartLine = line
                    StartColumn = column
                    EndLine = 0
                    EndColumn = 0
                })
        Fingerprint = ""
        Properties = Map.empty
    }

/// A note about code that nothing is known about, which the report shows.
let private notLookedAt path line message : Finding =
    { finding hidden Severity.Note (Some path) line 0 message with
        Properties = Map.ofList [ Report.leftOutProperty, "true" ]
    }

/// The outcomes of the mutants that the change is responsible for, with a finding for each that no test noticed, and
/// notes about added code that has no mutants because it depends on a symbol.
let private judgeFile (added: Classify.AddedLines) (path: string) (file: JsonElement) =
    let source = file.GetProperty("source").GetString()
    // The numbers cannot be compared with those of the change then, so everything in the file counts.
    let isShifted =
        otherLines.IsMatch source || lineDirective.IsMatch(withoutFormatting source)

    let isGenuine =
        not (source.Contains(coveredBlock, StringComparison.OrdinalIgnoreCase))

    let lines = source.Split '\n' |> Array.map _.TrimEnd('\r')

    let addedLines =
        match added with
        | Classify.All -> [| 1 .. lines.Length |]
        | Classify.Lines added -> Set.toArray added

    let isAdded (place: Place) =
        match added with
        | Classify.All -> true
        // An expression on several lines changed when one of them did.
        | Classify.Lines _ -> isShifted || hasBetween place.Line place.EndLine addedLines

    let mutants =
        [|
            for mutant in file.GetProperty("mutants").EnumerateArray() -> placeOf mutant, mutant
        |]

    let judged =
        [
            for place, mutant in mutants do
                match (if isAdded place then outcomeOf isGenuine mutant else None) with
                | None -> ()
                | Some Noticed -> Noticed, None
                | Some outcome ->
                    let replacement =
                        match mutant.TryGetProperty "replacement" with
                        | true, value when value.ValueKind = JsonValueKind.String -> quote (value.GetString())
                        | _ -> ""

                    let change =
                        match (if isShifted then None else codeAt lines place) with
                        | Some code -> $"`{quote code}` becomes `{replacement}`"
                        | None -> $"code becomes `{replacement}`"

                    let line, column = if isShifted then 0, 0 else place.Line, place.Column

                    let rule, message =
                        match outcome with
                        | Noticed
                        | Unnoticed -> survived, $"No test fails when {change}."
                        | Unreached -> notReached, $"No test runs the code where {change}."
                        | Hidden reason ->
                            hidden, $"Stryker was told not to test that {change} ({(quote reason).TrimEnd '.'})."

                    outcome, Some(finding rule Severity.Warning (Some path) line column message)
        ]

    let visibleLines = lineEnd.Split source |> Array.map withoutFormatting

    let isCode (line: int) =
        let text = visibleLines[line - 1].Trim()
        text <> "" && not (text.StartsWith '#') && not (text.StartsWith "//")

    let withoutMutants =
        let parts = conditionalParts visibleLines

        if isShifted then
            [
                if
                    parts
                    |> List.exists (fun (first, last) -> Seq.exists isCode (seq { first..last }))
                then
                    notLookedAt
                        path
                        0
                        "The file has code in an #if, and nothing tells whether Stryker tested it, because the line numbers of the compiler are other ones."
            ]
        else
            let starts = mutants |> Array.map (fun (place, _) -> place.Line) |> Array.sort

            [
                for first, last in parts do
                    if not (hasBetween first last starts) then
                        let index = Array.BinarySearch(addedLines, first)
                        let mutable next = if index < 0 then ~~~index else index

                        while next < addedLines.Length
                              && addedLines[next] <= last
                              && not (isCode addedLines[next]) do
                            next <- next + 1

                        if next < addedLines.Length && addedLines[next] <= last then
                            notLookedAt
                                path
                                addedLines[next]
                                "Stryker tested nothing in this part of an #if: its build leaves the code out, or there is nothing to change in it."
            ]

    judged, withoutMutants

/// The changed C# files with added lines, from the top of the repository.
type private Files =
    {
        /// In the directory of the project.
        Own: string list
        /// In other directories. The project can have any of them.
        Others: string list
        /// Whether the project can have changed code.
        CanMatter: bool
    }

let private filesOf (root: string) (mutation: Mutation) (changes: Classify.Changes) : Files =
    let isIn (project: string) (path: string) =
        let directory = (Path.GetDirectoryName project).Replace('\\', '/')

        directory = ""
        || path.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase)

    let hasExtension (extensions: string list) (path: string) =
        extensions
        |> List.exists (fun e -> path.EndsWith(e, StringComparison.OrdinalIgnoreCase))

    let changed = Classify.changedFiles changes

    let own, others =
        changed
        |> List.filter (fun path ->
            hasExtension [ ".cs" ] path
            && Classify.addedLines changes path <> Some(Classify.Lines Set.empty)
            && File.Exists(Path.Combine(root, path)))
        |> List.partition (isIn mutation.Project)

    let isTest path =
        mutation.Tests |> List.exists (fun tests -> isIn tests path)

    {
        Own = own
        Others = others
        // A change of only tests is common, and Stryker takes a while. The project gets their code only when a file
        // that builds it says so.
        CanMatter =
            not own.IsEmpty
            || others |> List.exists (isTest >> not)
            || (not others.IsEmpty
                && changed |> List.exists (hasExtension [ "proj"; ".props"; ".targets"; ".rsp" ]))
    }

/// Whether Stryker can leave out a file because of what it says about itself.
let private saysGenerated (root: string) (path: string) : bool =
    match SarifInput.readOrdinary (Path.Combine(root, path)) with
    | Ok text -> text.Contains("<auto", StringComparison.OrdinalIgnoreCase)
    | Error _ -> true

/// The findings of a report for the changed files, by their names in the repository.
let private judge
    (root: string)
    (project: string)
    (changes: Classify.Changes)
    (files: Files)
    (threshold: int)
    (text: string)
    : Finding list =
    use report = JsonDocument.Parse text
    let top = report.RootElement.GetProperty("projectRoot").GetString()
    let directory = Path.Combine(root, Path.GetDirectoryName project)

    let reported =
        [
            for file in report.RootElement.GetProperty("files").EnumerateObject() do
                // From the project, because the top of the repository can have several names.
                let full =
                    Path.GetFullPath(Path.Combine(directory, Path.GetRelativePath(top, Path.Combine(top, file.Name))))

                Path.GetRelativePath(root, full).Replace('\\', '/'), file.Value
        ]

    let given = set (files.Own @ files.Others)

    let results =
        [
            for path, file in reported do
                match Classify.addedLines changes path with
                | Some added when Classify.changedNames changes [ path ] |> Set.exists given.Contains ->
                    judgeFile added path file
                | Some _
                | None -> ()
        ]

    let judged = results |> List.collect fst
    let names = Classify.changedNames changes (reported |> List.map fst)

    let notInReport =
        [
            for path in
                files.Own
                @ (files.Others
                   |> List.filter (fun path -> not (names.Contains path) && saysGenerated root path)) do
                if not (names.Contains path) then
                    notLookedAt
                        path
                        0
                        "Stryker did not look at the file: it is not in the project, or says that a tool wrote it."
        ]

    let noticed =
        judged |> List.filter (fun (outcome, _) -> outcome = Noticed) |> List.length

    let isTooLow = noticed * 100 < threshold * judged.Length
    let found = judged |> List.choose snd

    [
        if isTooLow then
            // Rounded down: a score that is too low never looks like the threshold.
            let score = noticed * 1000 / judged.Length

            finding
                tooLow
                Severity.Error
                None
                0
                0
                $"The mutation score of the added lines in {project} is {score / 10}.{score % 10} %% ({noticed} of {judged.Length}), and has to be at least {threshold} %%."

            yield! found
        else
            // They say which tests are missing, which is for information when there are enough.
            yield! found |> List.map (fun f -> { f with Severity = Severity.Note })

        yield! results |> List.collect snd
        yield! notInReport
    ]

/// The files that make the directory of the project choose another tool or SDK than the top of the repository, where a
/// change of them is GATE003. Looked for on the disk, because git does not name those that it ignores or behind a link.
let private choosesTool (root: string) (project: string) : string list =
    (Path.GetDirectoryName project).Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
    |> Array.scan (fun parent name -> parent + name + "/") ""
    |> Array.skip 1
    |> List.ofArray
    |> List.collect (fun directory ->
        [ ".config/dotnet-tools.json"; "dotnet-tools.json"; "global.json" ]
        |> List.map (fun name -> directory + name))
    |> List.filter (fun path -> File.Exists(Path.Combine(root, path)))

/// Runs the tool on the changed files, and judges what it did with the added lines.
let run
    (executable: string, firstArgs: string list)
    (root: string)
    (changes: Classify.Changes)
    (threshold: int)
    (mutation: Mutation)
    (step: Step)
    : Async<StepResult> =
    async {
        let redact = Redact.forThisProcess ()

        let failed reason output =
            failed step.Id reason output |> redactResult redact

        let finished findings unplaced duration =
            {
                Id = step.Id
                Outcome = Finished
                Findings = findings
                Rules = [ survived; notReached; tooLow; hidden ] |> List.map Hints.rule
                Unplaced = unplaced
                // It only looks at the change.
                FailOn = Some Severity.Warning
                Duration = duration
            }
            |> redactResult redact

        let files = filesOf root mutation changes
        let directory = Path.Combine(root, Path.GetDirectoryName mutation.Project)

        match OutputDirectory.forStep root step.Id with
        | Error reason -> return failed reason []
        | Ok _ when not (File.Exists(Path.Combine(root, mutation.Project))) ->
            return failed $"there is no {mutation.Project}" []
        | Ok _ when not files.CanMatter -> return finished [] 0 TimeSpan.Zero
        | Ok _ when not (choosesTool root mutation.Project).IsEmpty ->
            let names = choosesTool root mutation.Project |> String.concat ", "

            return
                failed
                    $"{names} can choose another Stryker or SDK; only those at the top of the repository may do that"
                    []
        | Ok output ->
            let config = Path.Combine(output, "stryker-config.json")

            let inProject =
                files.Own @ files.Others
                |> List.map (fun path -> Path.GetRelativePath(directory, Path.Combine(root, path)).Replace('\\', '/'))

            File.WriteAllText(config, configOf root mutation inProject)

            let args =
                [
                    yield! firstArgs
                    "--config-file"
                    config
                    "--output"
                    output
                    "--skip-version-check"
                ]

            let! outcome =
                Process.run
                    { Process.spec executable args directory with
                        Timeout = step.Timeout
                        MaxOutputBytes = maxOutput
                    }

            match outcome with
            | Error e -> return failed (Process.describe e) []
            | Ok result when isMissingTool Tools.stryker.Command result ->
                return
                    failed
                        ("GATE002: Stryker is not installed; use `dotnet tool restore` or "
                         + "`dotnet tool install dotnet-stryker`")
                        (lastLines redact result)
            | Ok result when result.ExitCode <> 0 ->
                return failed $"Stryker ended with exit code {result.ExitCode}" (lastLines redact result)
            | Ok result ->
                let judged =
                    try
                        SarifInput.readText root step.Id reportFile
                        |> Result.map (judge root mutation.Project changes files threshold)
                        |> Result.bind (fun findings ->
                            if findings.Length > SarifInput.maxFindings then
                                Error $"more than {SarifInput.maxFindings} findings"
                            else
                                SarifInput.toResult
                                    root
                                    [
                                        {
                                            ToolName = "stryker"
                                            ToolVersion = None
                                            Rules = []
                                            Findings = findings
                                        }
                                    ])
                    with
                    | :? JsonException
                    | :? KeyNotFoundException
                    | :? InvalidOperationException
                    | :? FormatException
                    | :? ArgumentException
                    | :? IOException as ex -> Error ex.Message

                match judged with
                | Error reason -> return failed $"Stryker gave no result: {reason}" (lastLines redact result)
                | Ok found -> return finished found.Findings found.Unplaced result.Duration
    }
