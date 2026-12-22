/// Finds the functions of C# code that are above a limit. Nothing is built and no other tool runs.
module AgentGates.Gate.CSharpComplexityStep

open System
open System.Collections.Generic
open System.Diagnostics
open System.IO
open System.Security.Cryptography
open System.Threading
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Gate.Config
open AgentGates.Gate.CSharpComplexity
open AgentGates.Gate.Step

let private rules = [ "CSM001"; "CSM002"; "CSM003"; "CSM004" ]

let private directoryOf (path: string) =
    match path.LastIndexOf '/' with
    | -1 -> ""
    | i -> path.Substring(0, i)

let private hasExtension (extension: string) (path: string) =
    path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)

/// Largest file that is measured, in bytes.
let private maxFile = 5 * 1024 * 1024

/// Whether the name of a file says that a tool wrote it.
let private hasGeneratedName (path: string) =
    [ ".g.cs"; ".g.i.cs"; ".designer.cs"; ".generated.cs" ]
    |> List.exists (fun e -> hasExtension e path)

/// Whether a path has a link in it. Directories are remembered.
let private linkFinder (root: string) : string -> bool =
    let known = Dictionary<string, bool>()

    let isLink (path: string) =
        not (isNull (FileInfo(Path.Combine(root, path))).LinkTarget)

    let rec hasLink (directory: string) =
        match known.TryGetValue directory with
        | true, found -> found
        | false, _ ->
            let found = directory <> "" && (isLink directory || hasLink (directoryOf directory))

            known[directory] <- found
            found

    fun path -> isLink path || hasLink (directoryOf path)

/// Whether the text of a project says that it has tests, whatever the properties are.
let private isTestProject (text: string) : bool =
    not (text.Contains("Condition", StringComparison.OrdinalIgnoreCase))
    && FSharpAnalyzersStep.isTestProject text

/// Whether a file belongs to a project with tests: the nearest directory above it with a project decides. All projects
/// there must have tests, so that another one beside the real one changes nothing.
let private testFiles (root: string) (hasLink: string -> bool) (files: string list) : string -> bool =
    let projects =
        files
        |> List.filter (hasExtension ".csproj")
        |> List.groupBy directoryOf
        |> List.map (fun (directory, projects) ->
            directory,
            projects
            |> List.forall (fun project ->
                try
                    not (hasLink project)
                    && SarifInput.readOrdinary (Path.Combine(root, project))
                       |> Result.exists isTestProject
                with
                | :? IOException
                | :? UnauthorizedAccessException -> false))
        |> dict

    let rec isTest (directory: string) =
        match projects.TryGetValue directory with
        | true, found -> found
        | false, _ -> directory <> "" && isTest (directoryOf directory)

    directoryOf >> isTest

/// The largest parts first: `if +5 (lines 7, 9), while +1 (line 5)`.
let private describeParts (parts: (string * int * int) list) : string =
    let describe (what: string, found: (string * int * int) list) =
        let lines = found |> List.map (fun (_, _, line) -> line) |> List.distinct
        let shown = lines |> List.truncate 5 |> List.map string |> String.concat ", "
        let more = if lines.Length > 5 then ", ..." else ""
        let word = if lines.Length = 1 then "line" else "lines"
        $"{what} +{found |> List.sumBy (fun (_, amount, _) -> amount)} ({word} {shown}{more})"

    parts
    |> List.groupBy (fun (what, _, _) -> what)
    |> List.sortBy (fun (_, found) -> -(found |> List.sumBy (fun (_, amount, _) -> amount)))
    |> List.truncate 5
    |> List.map describe
    |> String.concat ", "

let private finding (path: string) (ruleId: string) (message: string) : Finding =
    {
        Tool = "gate"
        RuleId = ruleId
        Severity = Severity.Warning
        Message = message
        Location = Some(fileLocation path)
        Fingerprint = ""
        Properties = Map.empty
    }

let private judge (limits: Limits) (path: string) (unit: Unit) : Finding list =
    let name = Text.shorten 200 unit.Name

    [
        "CSM001",
        unit.Complexity,
        limits.Complexity,
        $"cognitive complexity of '{name}' is {unit.Complexity} (limit {limits.Complexity}): {describeParts unit.Parts}"
        "CSM002",
        unit.Nesting,
        limits.Nesting,
        $"'{name}' has {unit.Nesting} levels of nested control flow (limit {limits.Nesting})"
        "CSM003",
        unit.Parameters,
        limits.Parameters,
        $"'{name}' has {unit.Parameters} parameters (limit {limits.Parameters})"
        "CSM004", unit.Length, limits.Length, $"'{name}' has {unit.Length} lines with code (limit {limits.Length})"
    ]
    |> List.filter (fun (_, value, limit, _) -> value > limit)
    |> List.map (fun (ruleId, value, _, message) ->
        { finding path ruleId message with
            Location =
                Some
                    { fileLocation path with
                        StartLine = unit.Line
                        StartColumn = unit.Column
                        EndLine = unit.Line
                        EndColumn = unit.Column
                    }
            Properties =
                Map
                    [
                        "metric.value", string value
                        "metric.direction", "higher-is-worse"
                        SarifInput.subjectProperty, unit.Name
                    ]
        })

/// A file that was not measured. With its content, so that it is a new finding when it changes.
let private notMeasured (path: string) (content: string) (reason: string) : Finding =
    { finding path "CSM001" $"not measured: {reason}" with
        Properties = Map [ SarifInput.subjectProperty, $"not measured {content}" ]
    }

let private hashOf (file: FileInfo) : string =
    use stream = file.OpenRead()
    Convert.ToHexString(SHA256.HashData stream)

/// Findings that do not count, because of what the file is. They are still shown: a change can say that its code is
/// something else.
let private asNotes (why: string) (findings: Finding list) : Finding list =
    findings
    |> List.map (fun f ->
        { f with
            Severity = Severity.Note
            Message = $"{f.Message}; does not count, because {why}"
        })

/// The findings of a file. None for one that is gone. `stop` ends it when the time is up.
let private judgeFile
    (stop: CancellationToken)
    (root: string)
    (hasLink: string -> bool)
    (isTest: string -> bool)
    (limits: Limits)
    (path: string)
    : Finding list =
    try
        let file = FileInfo(Path.Combine(root, path))

        if hasLink path then
            // The compiler follows it. Where it leads is part of what it is.
            [ notMeasured path $"link {file.LinkTarget}" "it is a link, or in one" ]
        elif not file.Exists || file.Length = 0L then
            []
        else
            let measured =
                if file.Length > int64 maxFile then
                    Error $"it is larger than {maxFile / 1024 / 1024} MB"
                else
                    SarifInput.readOrdinary file.FullName |> Result.bind (measure stop)

            let findings, isGenerated =
                match measured with
                | Ok measured -> measured.Units |> List.collect (judge limits path), measured.IsGenerated
                | Error reason -> [ notMeasured path (hashOf file) reason ], false

            if isTest path then
                asNotes "its project has tests" findings
            elif isGenerated || hasGeneratedName path then
                asNotes "a tool wrote the file" findings
            else
                findings
    with
    | :? IOException
    | :? UnauthorizedAccessException as ex -> [ notMeasured path "" ex.Message ]

/// Measures the C# files that git does not ignore.
let run (repo: Git.Repo) (measures: Measures) (step: Step) : Async<StepResult> =
    async {
        let root = Git.repoRoot repo
        let redact = Redact.forThisProcess ()
        let clock = Stopwatch.StartNew()

        let failed reason =
            failed step.Id reason [] |> redactResult redact

        let! tracked = Git.listFiles repo None
        let! untracked = Git.untrackedFiles repo

        match tracked, untracked with
        | Error e, _
        | _, Error e -> return failed (Git.describe e)
        | Ok tracked, Ok untracked ->
            let files =
                tracked @ (untracked |> List.map _.Value)
                |> List.distinct
                // The names in the index are what somebody wrote there.
                |> List.filter (Paths.ofGitPath >> Result.isOk)

            let hasLink = linkFinder root

            let isTest =
                if measures.IncludeTests then
                    fun _ -> false
                else
                    testFiles root hasLink files

            use timer = new CancellationTokenSource(step.Timeout)
            let found = List<Finding>()

            for path in files do
                if hasExtension ".cs" path && not timer.IsCancellationRequested then
                    found.AddRange(judgeFile timer.Token root hasLink isTest measures.Limits path)

            let placed =
                SarifInput.toResult
                    root
                    [
                        {
                            ToolName = "gate"
                            ToolVersion = None
                            Rules = rules |> List.map Hints.rule
                            Findings = List.ofSeq found
                        }
                    ]

            match placed with
            | _ when timer.IsCancellationRequested ->
                return failed $"it took longer than {step.Timeout.TotalSeconds} seconds"
            | Error reason -> return failed reason
            | Ok placed ->
                return
                    {
                        Id = step.Id
                        Outcome = Finished
                        Findings = placed.Findings
                        Rules = placed.Rules
                        Unplaced = placed.Unplaced
                        FailOn = None
                        Duration = clock.Elapsed
                    }
                    |> redactResult redact
    }
