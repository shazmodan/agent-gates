/// Reads the SARIF file that a step wrote.
module AgentGates.Gate.SarifInput

open System
open System.IO
open System.Text.RegularExpressions
open AgentGates.Core
open AgentGates.Core.Findings

/// Largest file, in bytes.
let maxSize = 100L * 1024L * 1024L

/// Most findings of a step.
let maxFindings = 100_000

/// A finding whose location is a file of the repository, or that has none: a tool can name any path.
let private locate (root: string) (finding: Finding) : Finding =
    let toRepo (path: string) =
        if Path.IsPathFullyQualified path then
            try
                Paths.findInRepository root path
            with
            | :? ArgumentException
            | :? IOException -> None
        else
            Paths.repoPath path |> Result.toOption

    { finding with
        Location =
            finding.Location
            |> Option.bind (fun l ->
                toRepo l.Path
                |> Option.map (fun path ->
                    { l with
                        Path = path.Value
                        StartLine = max 0 l.StartLine
                    }))
    }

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

/// Reads a file below a directory. It must be an ordinary file there: the step ran code of the repository.
let read
    (root: string)
    (directory: string)
    (relativePath: string)
    : Result<Finding list * Sarif.ReadRule list, string> =
    let problem reason = Error $"could not read SARIF: {reason}"

    try
        match Paths.repoPath relativePath with
        | Error e -> problem (Paths.describe e)
        | Ok path ->
            match Paths.resolveWithin (Paths.canonicalRoot directory) path with
            | Error e -> problem (Paths.describe e)
            | Ok full ->
                let info = FileInfo full

                if not (isNull info.LinkTarget) then
                    problem "the file is a symbolic link"
                elif not info.Exists then
                    problem $"the step did not write {path.Value}"
                // Also what is no ordinary file, such as a pipe, which would wait for ever.
                elif info.Length = 0L then
                    problem "the file is empty"
                elif info.Length > maxSize then
                    problem "the file is larger than 100 MB"
                else
                    Sarif.read (File.ReadAllText full)
                    |> Result.bind (fun runs ->
                        let findings = runs |> List.collect _.Findings

                        if findings.Length > maxFindings then
                            problem $"more than {maxFindings} findings"
                        else
                            Ok(findings |> List.map (locate root >> withFingerprint), runs |> List.collect _.Rules))
    with
    | :? IOException
    | :? UnauthorizedAccessException as ex -> problem ex.Message
