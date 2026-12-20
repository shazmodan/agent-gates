/// Checks the format of C# with `dotnet format` and of F# with Fantomas, when there are files of the language.
module AgentGates.Gate.FormatStep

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

let private ruleId = "GATE010"

let private rule: Sarif.ReadRule =
    {
        Id = ruleId
        ShortDescription = Some "File not formatted"
        HelpText = Some "Run `dotnet format` for C# and `dotnet fantomas .` for F#."
    }

/// Largest output that is kept of a program, in bytes.
let private maxOutput = 20 * 1024 * 1024

/// Largest report of `dotnet format`, in bytes.
let private maxReport = 100L * 1024L * 1024L

/// What a formatter says: the files that it would change, or why it could not tell, with lines of its output.
type private Checked = Result<string list, string * string list>

/// The files in a report of `dotnet format`.
let readReport (json: string) : Result<string list, string> =
    try
        use document = JsonDocument.Parse json

        Ok
            [
                for file in document.RootElement.EnumerateArray() do
                    if file.GetProperty("FileChanges").GetArrayLength() > 0 then
                        match file.GetProperty("FilePath").GetString() with
                        | null
                        | "" -> invalidOp "a file has no path"
                        | path -> path
            ]
    with
    | :? JsonException
    | :? InvalidOperationException
    | :? KeyNotFoundException as ex -> Error $"could not read the report of dotnet format: {ex.Message}"

/// What Fantomas says about files.
type FantomasOutput =
    {
        /// Files that it would change, which it writes to its output.
        Unformatted: string list
        /// Files that it could not read, which are in its errors.
        Unreadable: string list
        /// Other lines about files. They start as those above, but nobody knows which file they mean.
        Unknown: string list
    }

/// Reads its text, which is the only report that it has.
let readFantomas (output: string) : FantomasOutput =
    let lines = Text.splitLines output

    let files pattern =
        lines
        |> List.choose (fun line ->
            let found = Regex.Match(line, pattern, RegexOptions.CultureInvariant)
            if found.Success then Some found.Groups[1].Value else None)

    let unformatted = @"^! (.+) needs formatting\.$"
    let unreadable = @"^x (.+) could not be parsed by Fantomas:$"

    {
        Unformatted = files unformatted
        Unreadable = files unreadable
        Unknown =
            lines
            |> List.filter (fun line ->
                Regex.IsMatch(line, "^[!x] ", RegexOptions.CultureInvariant)
                && not (Regex.IsMatch(line, unformatted, RegexOptions.CultureInvariant))
                && not (Regex.IsMatch(line, unreadable, RegexOptions.CultureInvariant)))
    }

/// The files to format, or why that is not known. `isKnown` is for the files that git does not ignore: Fantomas
/// also looks at ignored ones, such as build output.
let judgeFantomas
    (isKnown: string -> bool)
    (exitCode: int)
    (output: string)
    : Result<string list, string * string list> =
    let said = readFantomas output

    match exitCode, said.Unknown, said.Unreadable |> List.filter isKnown with
    | 0, [], _ -> Ok []
    | _, (_ :: _ as lines), _ -> Error("Fantomas said something about files that this version does not know", lines)
    | _, [], (_ :: _ as files) -> Error($"Fantomas could not read {files.Length} files", files)
    | _, [], [] when not said.Unformatted.IsEmpty || not said.Unreadable.IsEmpty -> Ok said.Unformatted
    | code, [], [] -> Error($"Fantomas ended with exit code {code}", [])

let private runDotnet (root: string) (step: Step) (args: string list) =
    let spec = Process.spec "dotnet" args root

    Process.run
        { spec with
            Timeout = step.Timeout
            MaxOutputBytes = maxOutput
            Environment =
                { spec.Environment with
                    Set = ("MSBUILDDISABLENODEREUSE", "1") :: spec.Environment.Set
                }
        }

let private checkCSharp redact root (solution: string option) (step: Step) : Async<Checked> =
    async {
        let args =
            [ "format" ]
            @ Option.toList solution
            @ [ "--verify-no-changes"; "--report"; $".gate/run/{step.Id}/cs" ]

        match! runDotnet root step args with
        | Error e -> return Error(Process.describe e, [])
        | Ok result when result.ExitCode = 0 -> return Ok []
        | Ok result when result.ExitCode = 2 ->
            return
                OutputDirectory.findResult root step.Id "cs/format-report.json"
                |> Result.bind (fun path ->
                    try
                        if FileInfo(path).Length > maxReport then
                            Error "the report of dotnet format is too large"
                        else
                            readReport (File.ReadAllText path)
                    with
                    | :? IOException
                    | :? UnauthorizedAccessException as ex -> Error ex.Message)
                |> Result.mapError (fun reason -> reason, lastLines redact result)
        | Ok result -> return Error($"dotnet format ended with exit code {result.ExitCode}", lastLines redact result)
    }

let private checkFSharp redact root (isKnown: string -> bool) (step: Step) : Async<Checked> =
    async {
        match! runDotnet root step [ "fantomas"; "--check"; "." ] with
        | Error e -> return Error(Process.describe e, [])
        | Ok result when isMissingTool "fantomas" result ->
            return
                Error(
                    "GATE002: Fantomas is not installed; use `dotnet tool restore` or `dotnet tool install fantomas`",
                    lastLines redact result
                )
        | Ok result ->
            return
                judgeFantomas isKnown result.ExitCode (result.StdOut + "\n" + result.StdErr)
                |> Result.mapError (fun (reason, lines) ->
                    let lines =
                        if lines.IsEmpty then
                            lastLines redact result
                        else
                            lines |> List.truncate 20 |> List.map redact

                    reason, lines)
    }

let private hasExtension (extensions: string list) (path: string) =
    extensions
    |> List.exists (fun e -> path.EndsWith(e, StringComparison.OrdinalIgnoreCase))

/// Checks the files of the languages that the repository has.
let run (repo: Git.Repo) (solution: string option) (step: Step) : Async<StepResult> =
    async {
        let root = Git.repoRoot repo
        let redact = Redact.forThisProcess ()

        let failed reason output =
            failed step.Id reason output |> redactResult redact

        let! tracked = Git.listFiles repo None
        let! untracked = Git.untrackedFiles repo

        match tracked, untracked, OutputDirectory.forStep root step.Id with
        | Error e, _, _
        | _, Error e, _ -> return failed (Git.describe e) []
        | _, _, Error reason -> return failed reason []
        | Ok tracked, Ok untracked, Ok _ ->
            let files = tracked @ (untracked |> List.map _.Value)

            let comparer =
                if OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() then
                    StringComparer.OrdinalIgnoreCase
                else
                    StringComparer.Ordinal

            let known = HashSet<string>(files, comparer)

            let isKnown (path: string) =
                match Paths.repoPath path with
                | Ok path -> known.Contains path.Value
                // Not understood is not ignored.
                | Error _ -> true

            let! csharp =
                if files |> List.exists (hasExtension [ ".cs" ]) then
                    checkCSharp redact root solution step
                else
                    async.Return(Ok [])

            let! fsharp =
                if files |> List.exists (hasExtension [ ".fs"; ".fsi"; ".fsx" ]) then
                    checkFSharp redact root isKnown step
                else
                    async.Return(Ok [])

            let checks = [ csharp; fsharp ]

            let found: Finding list =
                checks
                |> List.collect (Result.defaultValue [])
                |> List.map (fun path ->
                    {
                        Tool = "gate"
                        RuleId = ruleId
                        Severity = Severity.Error
                        Message = "file not formatted"
                        Location = Some(fileLocation path)
                        Fingerprint = ""
                        Properties = Map.empty
                    })

            let problems =
                checks
                |> List.choose (fun result ->
                    match result with
                    | Ok _ -> None
                    | Error problem -> Some problem)

            let placed =
                SarifInput.toResult
                    root
                    [
                        {
                            ToolName = "gate"
                            ToolVersion = None
                            Rules = [ rule ]
                            Findings = found
                        }
                    ]

            match placed with
            | Error reason -> return failed reason []
            | Ok placed ->
                return
                    { failed "" [] with
                        Outcome =
                            if problems.IsEmpty then
                                Finished
                            else
                                Failed(problems |> List.map fst |> String.concat "; ", problems |> List.collect snd)
                        Findings =
                            placed.Findings
                            |> List.filter (fun f -> f.Location |> Option.forall (fun l -> isKnown l.Path))
                        Unplaced = placed.Unplaced
                        Rules = placed.Rules
                    }
                    |> redactResult redact
    }
