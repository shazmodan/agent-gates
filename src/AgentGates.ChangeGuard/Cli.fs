/// Command-line entry point for change-guard.
module AgentGates.ChangeGuard.Cli

open System.IO
open Argu

/// Command-line arguments.
type Arguments =
    | Version

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Version -> "print the version and exit."

/// Runs the tool, writing to `out` and `err`, and returns the process exit code.
let run (out: TextWriter) (err: TextWriter) (argv: string array) : int =
    let parser = ArgumentParser.Create<Arguments>(programName = "change-guard")

    try
        let results = parser.ParseCommandLine(argv, raiseOnUsage = false)

        if results.IsUsageRequested then
            out.WriteLine(parser.PrintUsage())
            0
        elif results.Contains Version then
            out.WriteLine(AgentGates.Core.Version.informationalVersion typeof<Arguments>.Assembly)
            0
        else
            err.WriteLine "change-guard: analysis is not implemented yet."
            2
    with :? ArguParseException as ex ->
        err.WriteLine ex.Message
        2

[<EntryPoint>]
let main argv =
    try
        run stdout stderr argv
    with ex ->
        eprintfn "change-guard: %s" ex.Message
        2
