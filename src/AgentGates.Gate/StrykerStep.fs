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

/// None for a mutant that says nothing about the tests.
let private outcomeOf (mutant: JsonElement) : Outcome option =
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
        // The mutants in the block are tested instead.
        | "Removed by block already covered filter"
        // It is in a file that did not change.
        | "Removed by mutate filter" -> None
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

/// The code at a place, on one line. None when it is not there.
let private codeAt (lines: string array) (place: Place) : string option =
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
            Some(first.Substring start + " …")
        else
            Some(first.Substring(start, max 0 (min (place.EndColumn - 1) first.Length - start)))

let private quote (code: string) =
    Text.shorten 100 (Text.normalizeWhitespace code)

/// A line that changes the numbers of the lines after it, in what Stryker reports too.
let private lineDirective =
    Regex(@"^\s*#\s*line\b", RegexOptions.Multiline ||| RegexOptions.CultureInvariant)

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

/// The outcomes of the mutants that the change is responsible for, with a finding for each that no test noticed.
let private judgeFile (added: Classify.AddedLines) (path: string) (file: JsonElement) =
    let source = file.GetProperty("source").GetString()
    let lines = source.ReplaceLineEndings("\n").Split '\n'
    // The numbers cannot be compared with those of the change then, so everything in the file counts.
    let isShifted = lineDirective.IsMatch source

    let isAdded (place: Place) =
        match added with
        | Classify.All -> true
        | Classify.Lines _ when isShifted -> true
        | Classify.Lines added ->
            // An expression on several lines changed when one of them did.
            added |> Set.exists (fun line -> place.Line <= line && line <= place.EndLine)

    [
        for mutant in file.GetProperty("mutants").EnumerateArray() do
            let place = placeOf mutant

            match (if isAdded place then outcomeOf mutant else None) with
            | None -> ()
            | Some outcome ->
                let change =
                    let replacement =
                        match mutant.TryGetProperty "replacement" with
                        | true, value when value.ValueKind = JsonValueKind.String -> quote (value.GetString())
                        | _ -> ""

                    match (if isShifted then None else codeAt lines place) with
                    | Some code -> $"`{quote code}` becomes `{replacement}`"
                    | None -> $"code becomes `{replacement}`"

                let line, column = if isShifted then 0, 0 else place.Line, place.Column

                let report rule message =
                    Some(finding rule Severity.Warning (Some path) line column message)

                outcome,
                match outcome with
                | Noticed -> None
                | Unnoticed -> report survived $"No test fails when {change}."
                | Unreached -> report notReached $"No test runs the code where {change}."
                | Hidden reason -> report hidden $"Stryker was told not to test that {change} ({reason.TrimEnd '.'})."
    ]

/// The findings of a report for the changed files, by their names in the repository.
let private judge
    (root: string)
    (project: string)
    (changes: Classify.Changes)
    (files: string list)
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

    let judged =
        [
            for path, file in reported do
                match Classify.addedLines changes path with
                | Some added -> yield! judgeFile added path file
                | None -> ()
        ]

    let names = Classify.changedNames changes (reported |> List.map fst)

    let notInReport =
        [
            for path in files do
                if not (names.Contains path) then
                    finding
                        hidden
                        Severity.Note
                        (Some path)
                        0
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

        yield! notInReport
    ]

/// The changed C# files in the directory of a project that have added lines, from the top of the repository.
let private filesOf (root: string) (project: string) (changes: Classify.Changes) : string list =
    let directory = (Path.GetDirectoryName project).Replace('\\', '/')
    let prefix = if directory = "" then "" else directory + "/"

    Classify.changedFiles changes
    |> List.filter (fun path ->
        path.EndsWith(".cs", StringComparison.OrdinalIgnoreCase)
        && path.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
        && Classify.addedLines changes path <> Some(Classify.Lines Set.empty)
        && File.Exists(Path.Combine(root, path)))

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
        | Ok _ when files.IsEmpty -> return finished [] 0 TimeSpan.Zero
        | Ok output ->
            let config = Path.Combine(output, "stryker-config.json")
            let length = (Path.GetDirectoryName mutation.Project).Length
            let inProject = files |> List.map (fun path -> path.Substring(length).TrimStart '/')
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
