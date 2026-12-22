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
/// so its own reason is only believed when `source` does not have it.
let private outcomeOf (source: string) (mutant: JsonElement) : Outcome option =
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
        | reason when
            reason = coveredBlock
            && not (source.Contains(coveredBlock, StringComparison.OrdinalIgnoreCase))
            ->
            None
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

/// What makes the line numbers of the compiler, and so of Stryker, other ones than those of git: a directive that sets
/// them, and what ends a line only for the compiler. A directive is also seen where it is none, such as in a string.
let private otherLines =
    Regex(@"#\W*line\b|\r(?!\n)|[\u0085\u2028\u2029]", RegexOptions.CultureInvariant)

let private directive =
    Regex(@"^\W*#\W*(if|endif)\b", RegexOptions.CultureInvariant)

/// The first and last line of each `#if` with its `#endif`, without those in another one.
let private conditionalRegions (lines: string array) : (int * int) list =
    let mutable depth = 0
    let mutable start = 0

    [
        for index in 0 .. lines.Length - 1 do
            // Most lines have none.
            let found =
                if lines[index].Contains '#' then
                    directive.Match(lines[index]).Groups[1].Value
                else
                    ""

            if found = "if" then
                if depth = 0 then
                    start <- index + 1

                depth <- depth + 1
            elif found = "endif" && depth > 0 then
                depth <- depth - 1

                if depth = 0 then
                    start, index + 1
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
    let lines = source.Split '\n' |> Array.map _.TrimEnd('\r')
    // The numbers cannot be compared with those of the change then, so everything in the file counts.
    let isShifted = otherLines.IsMatch source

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
                match (if isAdded place then outcomeOf source mutant else None) with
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

    let starts =
        if isShifted then
            [||]
        else
            mutants |> Array.map (fun (place, _) -> place.Line) |> Array.sort

    let isCode (line: int) =
        let text = lines[line - 1].Trim()
        text <> "" && not (text.StartsWith '#') && not (text.StartsWith "//")

    let withoutMutants =
        [
            for first, last in conditionalRegions lines do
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
                            "Stryker tested nothing in this #if: its build leaves the code out, or there is nothing to change in it."
        ]

    judged, withoutMutants

/// The changed C# files with added lines, from the top of the repository.
type private Files =
    {
        /// In the directory of the project.
        Own: string list
        /// In no directory of a project, so that any project can have them.
        Shared: string list
        /// All of them. Those of other projects are only tested when this one has them too.
        Given: string list
    }

let private filesOf (root: string) (project: string) (changes: Classify.Changes) : Files =
    let directory = (Path.GetDirectoryName project).Replace('\\', '/')
    let prefix = if directory = "" then "" else directory + "/"

    let given =
        Classify.changedFiles changes
        |> List.filter (fun path ->
            path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
            && Classify.addedLines changes path <> Some(Classify.Lines Set.empty)
            && File.Exists(Path.Combine(root, path)))

    let known = Dictionary<string, bool>()

    let rec isInProject (directory: string) =
        match known.TryGetValue directory with
        | true, result -> result
        | _ ->
            let result =
                Directory.EnumerateFiles(Path.Combine(root, directory), "*.*proj")
                |> Seq.isEmpty
                |> not
                || (directory <> "" && isInProject (Path.GetDirectoryName directory))

            known[directory] <- result
            result

    let own, others =
        given |> List.partition _.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)

    {
        Own = own
        Shared = others |> List.filter (Path.GetDirectoryName >> isInProject >> not)
        Given = given
    }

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

    let given = set files.Given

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
            for path in files.Own do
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

/// The changed files that make the directory of the project choose another tool or SDK than the top of the repository.
let private choosesTool (project: string) (changes: Classify.Changes) : string list =
    let above =
        (Path.GetDirectoryName project).Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
        |> Array.scan (fun parent name -> parent + name + "/") ""
        |> Array.skip 1

    Classify.changedFiles changes
    |> List.filter (fun path ->
        above
        |> Array.exists (fun directory ->
            [ ".config/dotnet-tools.json"; "dotnet-tools.json"; "global.json" ]
            |> List.exists (fun name -> path.Equals(directory + name, StringComparison.OrdinalIgnoreCase))))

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

        let files = filesOf root mutation.Project changes
        let directory = Path.Combine(root, Path.GetDirectoryName mutation.Project)

        match OutputDirectory.forStep root step.Id with
        | Error reason -> return failed reason []
        | Ok _ when not (File.Exists(Path.Combine(root, mutation.Project))) ->
            return failed $"there is no {mutation.Project}" []
        | Ok _ when files.Own.IsEmpty && files.Shared.IsEmpty -> return finished [] 0 TimeSpan.Zero
        | Ok _ when not (choosesTool mutation.Project changes).IsEmpty ->
            let names = choosesTool mutation.Project changes |> String.concat ", "

            return
                failed
                    $"the change has {names}, which can choose another Stryker or SDK; only those at the top of the repository are used"
                    []
        | Ok output ->
            let config = Path.Combine(output, "stryker-config.json")

            let inProject =
                files.Given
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
