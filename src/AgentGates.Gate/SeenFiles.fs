/// Which files fsharp-analyzers looked at. FSharp.CognitiveComplexity.Analyzers names them in the result, when it is
/// asked to (ADR-044). The text that the tool writes is not used: names in a repository can look like a line of it.
module AgentGates.Gate.SeenFiles

open System
open System.IO
open System.Text.Json
open AgentGates.Core

/// The rule of the results that name a file. It is no finding.
let rule = "FCC100"

/// Asks the analyzers for the files.
let variable: string * string = "FCC_REPORT_FILES", "1"

let private start = "Analyzed file: "

/// Whether a line of the output only repeats the name of a file. That is for people: nothing is decided with it.
let isAboutFile (line: string) =
    line.Contains($" {rule} : {start}", StringComparison.Ordinal)

/// The messages of the results that name a file.
let private messagesIn (sarif: string) : string list =
    use document = JsonDocument.Parse sarif

    let results =
        [
            for run in document.RootElement.GetProperty("runs").EnumerateArray() do
                match run.TryGetProperty "results" with
                | true, results -> yield! results.EnumerateArray()
                | false, _ -> ()
        ]

    results
    |> List.filter (fun result ->
        match result.TryGetProperty "ruleId" with
        | true, id -> id.ValueKind = JsonValueKind.String && id.GetString() = rule
        | false, _ -> false)
    |> List.map (fun result -> string (result.GetProperty("message").GetProperty("text").GetString()))

/// Whether a path stands for one file, whatever the disk has. A `..` after a link leads elsewhere for the system than
/// for .NET.
let private isExact (path: string) =
    path.Length <= Paths.maxFindLength
    && Path.IsPathFullyQualified path
    && String.Equals(Path.GetFullPath path, path, StringComparison.Ordinal)

/// Whether the tool looked at a file, by its full path, from the text of the result.
let read (sarif: string) : Result<string -> bool, string> =
    try
        let messages = messagesIn sarif

        match
            messages
            |> List.tryFind (fun message -> not (message.StartsWith(start, StringComparison.Ordinal)))
        with
        | Some message ->
            Error $"this version of the gate does not understand a message of {rule}: {Text.shorten 300 message}"
        // Every project has files, such as those that the build makes.
        | None when messages.IsEmpty ->
            Error
                "the analyzers do not say which files they looked at; one of them has to be FSharp.CognitiveComplexity.Analyzers 0.2.0 or later"
        | None ->
            // A project can have its files through a link: git has other names then.
            let seen =
                messages
                |> List.map _.Substring(start.Length)
                |> List.filter isExact
                |> List.distinct
                |> List.collect (fun path -> [ path; Paths.canonicalRoot path ])
                |> Paths.pathSet

            Ok(fun path -> seen.Contains path || seen.Contains(Paths.canonicalRoot path))
    with
    | :? JsonException
    | :? InvalidOperationException
    | :? Collections.Generic.KeyNotFoundException -> Error "the names of the files in its result cannot be read"
