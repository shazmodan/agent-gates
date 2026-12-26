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
let private findFile (root: string) (finder: Paths.Finder) (path: string) : string option =
    try
        if path.Length > Paths.maxFindLength then
            None
        else
            // The SDK can write this for the top of the repository, for builds that are the same everywhere.
            let path =
                if
                    path.StartsWith("/_/", StringComparison.Ordinal)
                    && File.Exists(Path.Combine(root, path.Substring 3))
                then
                    path.Substring 3
                else
                    path

            match Paths.repoPath path with
            | Ok path -> Some path.Value
            | Error _ -> finder.Find path |> Option.map _.Value
    with
    | :? ArgumentException
    | :? NotSupportedException
    | :? UnauthorizedAccessException
    | :? IOException -> None

/// Finds the files that a tool names in a repository. It remembers them: looking at links takes time, and many
/// findings are in the same file.
type Places(root: string) =
    let known = Dictionary<string, string option>()
    let finder = Paths.Finder(root, maxPathWork)

    /// Whether there was more to look at than allowed. What was found is not complete then.
    member _.Exceeded = finder.Exceeded

    /// The path in the repository, or None when it is not there.
    member _.Find(path: string) : string option =
        match known.TryGetValue path with
        | true, file -> file
        | _ ->
            let file = findFile root finder path
            known[path] <- file
            file

/// The property with what a measured value is about, such as the name of a function.
let subjectProperty = "metric.subject"

/// A fingerprint for a tool that gives none. Without the numbers in the message, so that a line number in it
/// does not make an old finding a new one, and without the directory of the repository, which is another one for
/// the base. Two findings with the same message in a file have the same one.
/// For a measured value, the name of what it is about is used instead of the message.
let ownFingerprint (root: string) (finding: Finding) : string =
    let path = finding.Location |> Option.map _.Path |> Option.defaultValue ""

    match finding.Properties.TryFind subjectProperty with
    // The message changes with the value.
    | Some subject -> fingerprint finding.Tool finding.RuleId path "" $"subject {subject}"
    | None ->
        let message = finding.Message.Replace(root, "").Replace(root.Replace('\\', '/'), "")
        fingerprint finding.Tool finding.RuleId path "" (Regex.Replace(message, "[0-9]", ""))

let private withFingerprint (root: string) (finding: Finding) : Finding =
    if finding.Fingerprint <> "" then
        finding
    else
        { finding with
            Fingerprint = ownFingerprint root finding
        }

/// Places the findings in the repository.
let toResult (root: string) (runs: Sarif.ReadRun list) : Result<SarifResult, string> =
    let places = Places root
    let mutable unplaced = 0

    let findings =
        [
            for finding in runs |> List.collect _.Findings do
                let location =
                    finding.Location
                    |> Option.bind (fun l ->
                        places.Find l.Path
                        |> Option.map (fun path ->
                            { l with
                                Path = path
                                StartLine = max 0 l.StartLine
                            }))

                if finding.Location.IsSome && location.IsNone then
                    unplaced <- unplaced + 1

                withFingerprint root { finding with Location = location }
        ]

    if places.Exceeded then
        Error "looking for its files takes too long: it names too many or too deep directories"
    else
        Ok
            {
                Findings = findings
                Rules = runs |> List.collect _.Rules
                Unplaced = unplaced
            }

/// The text of an ordinary file. What is checked is what is open, not what has its name a moment later.
let readOrdinary (path: string) : Result<string, string> =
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

/// The text of a file in the directory of a step.
let readText (root: string) (id: string) (relativePath: string) : Result<string, string> =
    let find () =
        OutputDirectory.findResult root id relativePath

    try
        find ()
        |> Result.bind readOrdinary
        // The links are looked at again, for something that the step left running.
        |> Result.bind (fun text -> find () |> Result.map (fun _ -> text))
    with
    | :? IOException
    | :? UnauthorizedAccessException as ex -> Error ex.Message

/// Reads a file in the directory of a step, and changes or leaves out each finding before it is placed.
let readWith
    (change: Finding -> Finding option)
    (root: string)
    (id: string)
    (relativePath: string)
    : Result<SarifResult, string> =
    let result =
        try
            readText root id relativePath
            |> Result.bind Sarif.read
            |> Result.bind (fun runs ->
                if (runs |> List.sumBy _.Findings.Length) > maxFindings then
                    Error $"more than {maxFindings} findings"
                else
                    runs
                    |> List.map (fun run ->
                        { run with
                            Findings = run.Findings |> List.choose change
                        })
                    |> toResult root)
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

/// Reads a file in the directory of a step.
let read (root: string) (id: string) (relativePath: string) : Result<SarifResult, string> =
    readWith Some root id relativePath
