/// Builds the repository and reads the warnings and errors from the binary log (ADR-017).
module AgentGates.Gate.BuildStep

open System
open System.IO
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Core.Process
open AgentGates.Gate.Config
open AgentGates.Gate.Step

/// A warning or an error of the build, as the log has it.
type Diagnostic =
    {
        Severity: Severity
        Code: string
        File: string
        Line: int
        Column: int
        Project: string
        Message: string
    }

let private tool = "dotnet-build"

/// Largest output that is kept of the build, in bytes.
let private maxOutput = 20 * 1024 * 1024

/// Most errors that are listed for a build that failed.
let private maxErrors = 20

let private textOf (text: string) = if isNull text then "" else text

/// Largest log that is read, in bytes. It is compressed.
let private maxLog = 200L * 1024L * 1024L

/// Longest message that is kept.
let private maxMessage = 10_000

/// The library has its own texts for messages in a log, for some languages only. Without this it takes the language
/// of the system, finds no text for a neutral one (as on many Linux systems) and cannot read the log.
let private useEnglishTexts =
    lazy (Microsoft.Build.Logging.StructuredLogger.Strings.Initialize "en-US")

/// The warnings and errors in a binary log, in the order of the build. An error when it was written under another
/// name: MSBuild writes the name in the log, and a build of this tool has one that nobody could know. An error when a part of it was not read:
/// the library goes on without that part, and what was in it would look like a build without warnings.
let readLog (path: string) : Result<Diagnostic list, string> =
    let found = ResizeArray<Diagnostic>()
    let name = Path.GetFileName path
    let mutable isOwn = false

    let add severity code file line column project message =
        // One more than allowed is enough to refuse the result.
        if found.Count <= SarifInput.maxFindings then
            found.Add
                {
                    Severity = severity
                    Code = textOf code
                    File = textOf file
                    Line = line
                    Column = column
                    Project = textOf project
                    Message = textOf message |> shorten maxMessage
                }

    try
        if FileInfo(path).Length > maxLog then
            failwith $"it is larger than {maxLog / 1024L / 1024L} MB"

        useEnglishTexts.Force()
        let reader = Microsoft.Build.Logging.StructuredLogger.BinLogReader()

        reader.add_WarningRaised (fun _ e ->
            add Severity.Warning e.Code e.File e.LineNumber e.ColumnNumber e.ProjectFile e.Message)

        reader.add_ErrorRaised (fun _ e ->
            add Severity.Error e.Code e.File e.LineNumber e.ColumnNumber e.ProjectFile e.Message)

        let mutable problem = None
        let mutable ended = false

        let report (reason: string) =
            if problem.IsNone then
                problem <- Some reason

        reader.add_OnException (fun ex -> report ex.Message)
        reader.add_RecoverableReadError (fun e -> report $"{e.ErrorType}: {e.GetFormattedMessage()}")

        reader.add_MessageRaised (fun _ e ->
            if not isOwn && (textOf e.Message).Contains(name, StringComparison.Ordinal) then
                isOwn <- true)

        reader.add_BuildFinished (fun _ _ -> ended <- true)
        reader.Replay path

        if problem.IsSome then
            Error $"could not read all of the log of the build: {shorten maxMessage problem.Value}"
        elif reader.HasEncounteredTruncation || not ended then
            Error "the log of the build has no end"
        elif not isOwn then
            Error "the log is not of this build"
        elif found.Count > SarifInput.maxFindings then
            Error $"more than {SarifInput.maxFindings} warnings and errors"
        else
            Ok(List.ofSeq found)
    with ex ->
        // The library throws many kinds of exceptions for a file that is no log.
        Error $"could not read the log of the build: {ex.Message}"

/// One finding for each place: a project is built once for each target framework, and says the same each time.
let toFindings (diagnostics: Diagnostic list) : Finding list =
    diagnostics
    |> List.map (fun d ->
        // Compilers give the full path, other tasks one that starts at the project.
        let file =
            if d.File = "" then
                d.Project
            elif Path.IsPathRooted d.File || d.Project = "" then
                d.File
            else
                Path.Combine(textOf (Path.GetDirectoryName d.Project), d.File)

        {
            Tool = tool
            RuleId = if d.Code = "" then "MSBUILD" else d.Code
            Severity = d.Severity
            Message = d.Message
            Location =
                if file = "" then
                    None
                else
                    Some
                        { fileLocation file with
                            StartLine = d.Line
                            StartColumn = d.Column
                            EndLine = d.Line
                        }
            Fingerprint = ""
            Properties = Map.empty
        })
    |> List.distinct

/// What a person or agent needs of an error that can be anywhere, also in a file that the change did not touch.
let private describeError (finding: Finding) =
    let place =
        match finding.Location with
        | Some l when l.StartLine > 0 -> $"{l.Path}:{l.StartLine}:{l.StartColumn}: "
        | Some l -> $"{l.Path}: "
        | None -> ""

    $"{place}{finding.RuleId}: {finding.Message}"

/// Builds the solution, or what `dotnet build` finds at the top of the repository.
let run (root: string) (solution: string option) (step: Step) : Async<StepResult> =
    async {
        let redact = Redact.forThisProcess ()

        let failed reason output =
            failed step.Id reason output |> redactResult redact

        match OutputDirectory.forStep root step.Id with
        | Error reason -> return failed reason []
        | Ok _ ->
            // A program that an earlier step or run left behind cannot have made a log with this name in it.
            let name = $"{Guid.NewGuid():N}.binlog"

            // Relative, because a ';' in the path of the repository would start an option of the log.
            let log = $".gate/run/{step.Id}/{name}"

            let args =
                [ "build" ]
                @ Option.toList solution
                @ [
                    "-nologo"
                    // What is up to date is not compiled, and gives no warnings.
                    "--no-incremental"
                    // Processes that stay would keep the output open, and the step would wait for them.
                    "-nodeReuse:false"
                    "-p:UseSharedCompilation=false"
                    $"-bl:{log};ProjectImports=None"
                ]

            let spec = Process.spec "dotnet" args root

            let! outcome =
                Process.run
                    { spec with
                        Timeout = step.Timeout
                        MaxOutputBytes = maxOutput
                        Environment =
                            { spec.Environment with
                                Set = ("MSBUILDDISABLENODEREUSE", "1") :: spec.Environment.Set
                            }
                    }

            match outcome with
            | Error e ->
                // What was written until then is of no use.
                OutputDirectory.forStep root step.Id |> ignore
                return failed (Process.describe e) []
            | Ok result ->
                let read =
                    OutputDirectory.findResult root step.Id name
                    |> Result.bind (fun path ->
                        if File.Exists path then
                            try
                                readLog path
                            finally
                                File.Delete path
                        else
                            Error "the build wrote no log")
                    |> Result.bind (fun diagnostics ->
                        SarifInput.toResult
                            root
                            [
                                {
                                    ToolName = tool
                                    ToolVersion = None
                                    Rules = []
                                    Findings = toFindings diagnostics
                                }
                            ])

                let output () = lastLines redact result

                match read with
                | Error reason when result.ExitCode = 0 -> return failed reason (output ())
                | Error reason ->
                    return failed $"GATE001: the build failed with exit code {result.ExitCode}; {reason}" (output ())
                | Ok found ->
                    let errors = found.Findings |> List.filter (fun f -> f.Severity = Severity.Error)

                    // A build that fails is never old: the change can break a file that it does not touch.
                    let outcome =
                        if result.ExitCode = 0 then
                            Finished
                        elif errors.IsEmpty then
                            Failed(
                                $"GATE001: the build failed with exit code {result.ExitCode} and without an error in its log",
                                output ()
                            )
                        else
                            Failed(
                                $"the build failed with {errors.Length} errors",
                                errors |> List.truncate maxErrors |> List.map (describeError >> redact)
                            )

                    return
                        {
                            Id = step.Id
                            Outcome = outcome
                            Findings = found.Findings
                            Rules = []
                            Unplaced = found.Unplaced
                            FailOn = None
                            Duration = result.Duration
                        }
                        |> redactResult redact
    }
