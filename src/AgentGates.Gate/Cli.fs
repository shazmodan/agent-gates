/// Command-line entry point for gate.
module AgentGates.Gate.Cli

open System
open System.IO
open Argu
open AgentGates.Core

/// Command-line arguments.
type Arguments =
    | Config of path: string
    | Version

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Config _ ->
                "configuration file, relative to the current directory (default: gate.json at the top of the repository)."
            | Version -> "print the version and exit."

/// The file from `--config`, or the one at the top of the repository.
let private findConfig (args: ParseResults<Arguments>) : Result<string, string> =
    match args.TryGetResult Config with
    | Some path -> Ok path
    | None ->
        Git.openRepo (Directory.GetCurrentDirectory())
        |> Async.RunSynchronously
        |> Result.mapError Git.describe
        |> Result.map (fun repo -> Path.Combine(Git.repoRoot repo, Config.defaultName))

let private readConfig (path: string) : Result<Config.GateConfig, string> =
    let result =
        try
            let info = FileInfo path

            if not info.Exists then
                Error "there is no such file"
            elif info.Length > int64 AgentGates.Core.Config.maxLength * 4L then
                Error "is too large"
            else
                Config.parse (File.ReadAllText path)
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? ArgumentException
        | :? NotSupportedException as ex -> Error ex.Message

    result |> Result.mapError (fun reason -> $"{path}: {reason}")

let private runSteps (_: Config.GateConfig) : Result<int, string> =
    Error "the configuration is valid, but this version cannot run steps yet"

/// Runs the tool, writing to `out` and `err`, and returns the process exit code.
let run (out: TextWriter) (err: TextWriter) (argv: string array) : int =
    let parser = ArgumentParser.Create<Arguments>(programName = "dotnet gate")

    try
        let results = parser.ParseCommandLine(argv, raiseOnUsage = false)

        if results.IsUsageRequested then
            out.WriteLine(parser.PrintUsage())
            0
        elif results.Contains Version then
            out.WriteLine(Version.informationalVersion typeof<Arguments>.Assembly)
            0
        else
            match findConfig results |> Result.bind readConfig |> Result.bind runSteps with
            | Ok exitCode -> exitCode
            | Error message ->
                err.WriteLine("gate: " + Text.sanitizeForTerminal message)
                2
    with :? ArguParseException as ex ->
        err.WriteLine ex.Message
        2

[<EntryPoint>]
let main argv =
    try
        run stdout stderr argv
    with ex ->
        eprintfn "gate: %s" (Text.sanitizeForTerminal ex.Message)
        2
