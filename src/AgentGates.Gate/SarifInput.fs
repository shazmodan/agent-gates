/// Reads the SARIF file that a step wrote.
module AgentGates.Gate.SarifInput

open System
open System.Collections.Generic
open System.IO
open System.Text.RegularExpressions
open AgentGates.Core
open AgentGates.Core.Findings

/// Largest file, in bytes.
let maxSize = 100L * 1024L * 1024L

/// Most findings of a step.
let maxFindings = 100_000

/// Most parts of paths that are looked at on the disk for the result of a step. The time limit of a step is over
/// by then, and a tool can name very many and very deep directories.
let private maxPathWork = 50_000

/// What a step found.
type SarifResult =
    {
        Findings: Finding list
        Rules: Sarif.ReadRule list
        /// How many findings named a place that is not in the repository.
        Unplaced: int
    }

/// The file of the repository that a tool means, if it is one: a tool can name any path.
let private findFile (canonical: string -> string) (root: string) (path: string) : string option =
    try
        match Paths.repoPath path with
        | Ok path -> Some path
        | Error _ ->
            let full = Path.Combine(root, path)

            match Paths.toRepoPath root full with
            | Ok path -> Some path
            // Outside, or inside by another name of the top directory. That takes longer to find out.
            | Error _ -> Paths.findInRepositoryWith canonical root full
        |> Option.map _.Value
    with
    | :? ArgumentException
    | :? NotSupportedException
    | :? UnauthorizedAccessException
    | :? IOException -> None

/// A fingerprint for a tool that gives none. Without the numbers in the message, so that a line number in it
/// does not make an old finding a new one. Two findings with the same message in a file have the same one.
let private withFingerprint (finding: Finding) : Finding =
    if finding.Fingerprint <> "" then
        finding
    else
        let path = finding.Location |> Option.map _.Path |> Option.defaultValue ""
        let message = Regex.Replace(finding.Message, "[0-9]", "")

        { finding with
            Fingerprint = fingerprint finding.Tool finding.RuleId path "" message
        }

/// Places the findings in the repository.
let private toResult (root: string) (runs: Sarif.ReadRun list) : Result<SarifResult, string> =
    // Looking at links takes time, and many findings are in the same file.
    let known = Dictionary<string, string option>()

    let directories = Dictionary<string, string>()
    let mutable work = 0

    // Above the limit nothing is the top of the repository any more, and the result is refused below.
    let canonical (directory: string) =
        match directories.TryGetValue directory with
        | true, real -> real
        | _ when work > maxPathWork -> ""
        | _ ->
            work <- work + (directory.Split([| '/'; '\\' |])).Length
            let real = Paths.canonicalRoot directory
            directories[directory] <- real
            real

    let find path =
        match known.TryGetValue path with
        | true, file -> file
        | _ ->
            let file = findFile canonical root path
            known[path] <- file
            file

    let mutable unplaced = 0

    let findings =
        [
            for finding in runs |> List.collect _.Findings do
                let location =
                    finding.Location
                    |> Option.bind (fun l ->
                        find l.Path
                        |> Option.map (fun path ->
                            { l with
                                Path = path
                                StartLine = max 0 l.StartLine
                            }))

                if finding.Location.IsSome && location.IsNone then
                    unplaced <- unplaced + 1

                withFingerprint { finding with Location = location }
        ]

    if work > maxPathWork then
        Error "looking for its files takes too long: it names too many or too deep directories"
    else
        Ok
            {
                Findings = findings
                Rules = runs |> List.collect _.Rules
                Unplaced = unplaced
            }

/// The text of an ordinary file. What is checked is what is open, not what has its name a moment later.
let private readOrdinary (path: string) : Result<string, string> =
    let info = FileInfo path

    if not info.Exists then
        Error "the step did not write it"
    // Also what is no ordinary file, such as a pipe, which would wait for ever when it is opened.
    elif info.Length = 0L then
        Error "the file is empty"
    else
        use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read)

        let special =
            FileAttributes.Device
            ||| FileAttributes.Directory
            ||| FileAttributes.ReparsePoint

        if
            not stream.CanSeek
            || File.GetAttributes stream.SafeFileHandle &&& special <> enum 0
        then
            Error "it is not an ordinary file"
        elif stream.Length > maxSize then
            Error $"the file is larger than {maxSize / 1024L / 1024L} MB"
        else
            // Not more than that, also when something still writes to it.
            let bytes = Array.zeroCreate<byte>(int stream.Length)
            let count = stream.ReadAtLeast(bytes, bytes.Length, false)
            use reader = new StreamReader(new MemoryStream(bytes, 0, count))
            Ok(reader.ReadToEnd())

/// Reads a file in the directory of a step.
let read (root: string) (id: string) (relativePath: string) : Result<SarifResult, string> =
    let find () =
        OutputDirectory.findResult root id relativePath

    let result =
        try
            find ()
            |> Result.bind readOrdinary
            // The links are looked at again, for something that the step left running.
            |> Result.bind (fun text -> find () |> Result.map (fun _ -> text))
            |> Result.bind Sarif.read
            |> Result.bind (fun runs ->
                if (runs |> List.sumBy _.Findings.Length) > maxFindings then
                    Error $"more than {maxFindings} findings"
                else
                    toResult root runs)
        with
        | :? IOException
        | :? UnauthorizedAccessException as ex -> Error ex.Message

    // `Sarif.read` says the same in its own errors.
    result
    |> Result.mapError (fun reason ->
        let prefix = "could not read SARIF"

        if reason.StartsWith(prefix, StringComparison.Ordinal) then
            reason
        else
            $"{prefix} '{relativePath}': {reason}")
