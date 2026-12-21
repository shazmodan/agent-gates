/// Reads the warnings and errors of a build from its binary log (ADR-017). A part of each tool that builds, and not of
/// `AgentGates.Core`: the library that it needs would come with every tool (ADR-027).
module AgentGates.BuildLog

open System
open System.IO
open AgentGates.Core
open AgentGates.Core.Findings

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

/// Most warnings and errors of a build.
let maxDiagnostics = 100_000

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
let read (path: string) : Result<Diagnostic list, string> =
    let found = ResizeArray<Diagnostic>()
    let name = Path.GetFileName path
    let mutable isOwn = false

    let add severity code file line column project message =
        // One more than allowed is enough to refuse the result.
        if found.Count <= maxDiagnostics then
            found.Add
                {
                    Severity = severity
                    Code = textOf code
                    File = textOf file
                    Line = line
                    Column = column
                    Project = textOf project
                    Message = textOf message |> Text.shorten maxMessage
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
            Error $"could not read all of the log of the build: {Text.shorten maxMessage problem.Value}"
        elif reader.HasEncounteredTruncation || not ended then
            Error "the log of the build has no end"
        elif not isOwn then
            Error "the log is not of this build"
        elif found.Count > maxDiagnostics then
            Error $"more than {maxDiagnostics} warnings and errors"
        else
            Ok(List.ofSeq found)
    with ex ->
        // The library throws many kinds of exceptions for a file that is no log.
        Error $"could not read the log of the build: {ex.Message}"
