/// The command line of `dotnet fsmutate`.
module AgentGates.FsMutate.Cli

open System.IO
open Argu
open AgentGates.Core

type private Arguments =
    | [<Unique>] Version

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Version -> "print the version and exit."

/// Runs the tool, writing to `out` and `err`, and returns the process exit code.
let run (out: TextWriter) (err: TextWriter) (argv: string array) : int =
    let parser = ArgumentParser.Create<Arguments>(programName = "dotnet fsmutate")

    try
        let args = parser.ParseCommandLine(argv, raiseOnUsage = false)

        if args.IsUsageRequested then
            out.WriteLine(parser.PrintUsage())
            0
        elif args.Contains Version then
            out.WriteLine(AgentGates.Core.Version.informationalVersion typeof<Arguments>.Assembly)
            0
        else
            err.WriteLine "fsmutate: this version has only --help and --version"
            2
    with :? ArguParseException as ex ->
        for line in Text.splitLines ex.Message do
            err.WriteLine(Text.sanitizeForTerminal line)

        2

[<EntryPoint>]
let main argv =
    let out, err = OutputFile.standardStreams ()
    run out err argv
