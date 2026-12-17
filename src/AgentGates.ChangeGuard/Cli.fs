/// Command-line entry point for change-guard.
module AgentGates.ChangeGuard.Cli

open Argu

/// Command-line arguments.
type Arguments =
    | Version
    | Since of ref: string

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Version -> "print the version and exit."
            | Since _ -> "base ref; the merge-base with HEAD is used (default: main)."

/// Runs the tool and returns the process exit code.
let run (argv: string array) : int =
    let parser =
        ArgumentParser.Create<Arguments>(programName = "change-guard", errorHandler = ProcessExiter())

    let results = parser.ParseCommandLine(argv, raiseOnUsage = false)

    if results.IsUsageRequested then
        printfn "%s" (parser.PrintUsage())
        0
    elif results.Contains Version then
        printfn "%s" (AgentGates.Core.Version.informationalVersion (typeof<Arguments>.Assembly))
        0
    else
        0

[<EntryPoint>]
let main argv =
    try
        run argv
    with ex ->
        eprintfn "change-guard: %s" ex.Message
        2
