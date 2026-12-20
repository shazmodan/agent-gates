/// Command-line entry point for change-guard.
module AgentGates.ChangeGuard.Cli

open System
open System.IO
open Argu
open AgentGates.Core
open AgentGates.Core.Findings

/// Values of `--format`.
type OutputFormat =
    | Text
    | Json

/// Values of `--fail-on`.
type FailOn =
    | Error
    | Warning

/// Command-line arguments.
type Arguments =
    | Since of ref: string
    | Head of ref: string
    | Repo of path: string
    | Format of OutputFormat
    | [<CustomCommandLine "--fail-on">] Fail_On of FailOn
    | Scope of glob: string
    | [<CustomCommandLine "--accept-config-change">] Accept_Config_Change
    | Version

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Since _ -> "base ref; its merge-base with the head is used (default: main)."
            | Head _ -> "analyze this commit instead of the working tree."
            | Repo _ -> "repository directory (default: the current directory)."
            | Format _ -> "output format (default: text)."
            | Fail_On _ -> "exit with 1 for findings of this severity or above (default: error)."
            | Scope _ -> "expected area of the change, such as src/Auth/**; repeatable. Enables CG050."
            | Accept_Config_Change -> "a person confirms that .changeguard.json changed; turns CG090 off."
            | Version -> "print the version and exit."

let private version () =
    AgentGates.Core.Version.informationalVersion typeof<Arguments>.Assembly

/// Analyzes the change and prints the report; returns the exit code.
let private analyze (unicode: bool) (out: TextWriter) (err: TextWriter) (args: ParseResults<Arguments>) : int =
    let fail (message: string) =
        err.WriteLine("change-guard: " + message)
        2

    let since = args.GetResult(Since, "main")
    let directory = args.GetResult(Repo, Directory.GetCurrentDirectory())

    let scope = args.GetResults Scope

    let settings =
        { Settings.defaults with
            Scope = scope
            AcceptConfigChange = args.Contains Accept_Config_Change
        }

    if List.exists String.IsNullOrWhiteSpace scope then
        fail "--scope needs a glob, such as src/Auth/**"
    else

        match Git.openRepo directory |> Async.RunSynchronously with
        | Result.Error e -> fail (Git.describe e)
        | Ok repo ->
            match
                Collect.run settings Rules.scannerFor repo since (args.TryGetResult Head)
                |> Async.RunSynchronously
            with
            | Result.Error e -> fail (Collect.describe e)
            | Ok changes ->
                let findings = Rules.evaluate changes

                let info: Report.ReportInfo =
                    {
                        Version = version ()
                        Since = since
                        BaseSha = changes.BaseSha
                        HeadSha = changes.HeadSha
                    }

                match args.GetResult(Format, Text) with
                | Text -> out.Write(Report.text unicode info findings)
                | Json -> out.Write(Report.json info findings)

                let failing (f: Finding) =
                    match args.GetResult(Fail_On, FailOn.Error), f.Severity with
                    | _, Severity.Error -> true
                    | FailOn.Warning, Severity.Warning -> true
                    | _ -> false

                if List.exists failing findings then 1 else 0

let private runWith (unicode: bool) (out: TextWriter) (err: TextWriter) (argv: string array) : int =
    let parser = ArgumentParser.Create<Arguments>(programName = "change-guard")

    try
        let results = parser.ParseCommandLine(argv, raiseOnUsage = false)

        if results.IsUsageRequested then
            out.WriteLine(parser.PrintUsage())
            0
        elif results.Contains Version then
            out.WriteLine(version ())
            0
        else
            analyze unicode out err results
    with :? ArguParseException as ex ->
        err.WriteLine ex.Message
        2

/// Runs the tool, writing to `out` and `err` with ASCII markers, and returns the process exit code.
let run (out: TextWriter) (err: TextWriter) (argv: string array) : int = runWith false out err argv

/// Whether the console shows the report's symbols: a UTF-8 terminal that did not ask for plain output.
let private consoleShowsUnicode () =
    not Console.IsOutputRedirected
    && Console.OutputEncoding.CodePage = 65001
    && String.IsNullOrEmpty(Environment.GetEnvironmentVariable "NO_COLOR")
    && Environment.GetEnvironmentVariable "TERM" <> "dumb"

[<EntryPoint>]
let main argv =
    try
        runWith (consoleShowsUnicode ()) stdout stderr argv
    with ex ->
        eprintfn "change-guard: %s" (Text.sanitizeForTerminal ex.Message)
        2
