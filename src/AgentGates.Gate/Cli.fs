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

/// The file from `--config`, or the one at the top of the repository. The latter must not be a link: a
/// person chose the former, but the repository decides where a link leads.
let private findConfig (args: ParseResults<Arguments>) : Result<string, string> =
    match args.TryGetResult Config with
    | Some path -> Ok path
    | None ->
        Git.openRepo (Directory.GetCurrentDirectory())
        |> Async.RunSynchronously
        |> Result.mapError Git.describe
        |> Result.bind (fun repo ->
            let file = Path.Combine(Git.repoRoot repo, Config.defaultName)

            if isNull (FileInfo file).LinkTarget then
                Ok file
            else
                Error $"{file}: is a symbolic link")

/// Reads a text file, but never more than the limit, whatever its size was a moment ago.
let private readText (path: string) : Result<string, string> =
    let limit = AgentGates.Core.Config.maxLength * 4
    use stream = File.OpenRead path
    use content = new MemoryStream()
    let buffer = Array.zeroCreate<byte> 65_536

    let rec copy () =
        match stream.Read(buffer, 0, buffer.Length) with
        | 0 -> true
        | count ->
            content.Write(buffer, 0, count)
            content.Length <= int64 limit && copy ()

    if copy () then
        content.Position <- 0L
        use reader = new StreamReader(content)
        Ok(reader.ReadToEnd())
    else
        Error "is too large"

let private readConfig (path: string) : Result<Config.GateConfig, string> =
    let result =
        try
            if File.Exists path then
                readText path |> Result.bind Config.parse
            else
                Error "there is no such file"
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
        for line in Text.splitLines ex.Message do
            err.WriteLine(Text.sanitizeForTerminal line)

        2

[<EntryPoint>]
let main argv =
    try
        run stdout stderr argv
    with ex ->
        eprintfn "gate: %s" (Text.sanitizeForTerminal ex.Message)
        2
