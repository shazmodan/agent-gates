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
    | Sarif

/// Values of `--fail-on`.
type FailOn =
    | Error
    | Warning

/// Command-line arguments.
type Arguments =
    | Since of ref: string
    | Head of ref: string
    | Repo of path: string
    | Config of path: string
    | Format of OutputFormat
    | Output of path: string
    | [<CustomCommandLine "--fail-on">] Fail_On of FailOn
    | Scope of glob: string
    | [<CustomCommandLine "--accept-config-change">] Accept_Config_Change
    | [<CustomCommandLine "--list-rules">] List_Rules
    | Explain of ruleId: string
    | Version

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Since _ -> "base ref; its merge-base with the head is used (default: main)."
            | Head _ -> "analyze this commit instead of the working tree."
            | Repo _ -> "repository directory (default: the current directory)."
            | Config _ ->
                "configuration file, relative to the current directory (default: .changeguard.json at the top of the repository, if it is there)."
            | Format _ -> "output format (default: text)."
            | Output _ ->
                "write the report to this file, relative to the current directory, instead of the standard output."
            | Fail_On _ -> "exit with 1 for findings of this severity or above (default: error)."
            | Scope _ -> "expected area of the change, such as src/Auth/**; repeatable. Enables CG050."
            | Accept_Config_Change -> "a person confirms that .changeguard.json changed; turns CG090 off."
            | List_Rules -> "print all rules with their default severity and exit."
            | Explain _ -> "print the document of a rule, such as CG001, and exit."
            | Version -> "print the version and exit."

let private version () =
    AgentGates.Core.Version.informationalVersion typeof<Arguments>.Assembly

/// What a run is about, when everything that the person gave can be used.
type private Plan =
    {
        Repo: Git.Repo
        Config: ConfigFile.Loaded
        Output: string option
    }

/// Analyzes the change and prints the report; returns the exit code.
let private analyze (unicode: bool) (out: TextWriter) (err: TextWriter) (args: ParseResults<Arguments>) : int =
    let since = args.GetResult(Since, "main")
    let directory = args.GetResult(Repo, Directory.GetCurrentDirectory())
    let scope = args.GetResults Scope
    let sync = Async.RunSynchronously

    let checkScope () =
        scope
        |> List.tryPick (fun glob ->
            match Globs.validate glob with
            | Ok() -> None
            | Result.Error reason -> Some $"--scope needs a glob, such as src/Auth/**; '{glob}' {reason}")
        |> function
            | Some message -> Result.Error message
            | None -> Ok()

    /// The commit to check, so that its configuration and its files are from the same one.
    let resolveHead repo =
        match args.TryGetResult Head with
        | None -> Ok None
        | Some ref ->
            Git.resolveCommit repo ref
            |> sync
            |> Result.map Some
            |> Result.mapError Git.describe

    let findOutput (repo: Git.Repo) =
        match args.TryGetResult Output with
        | None -> Ok None
        | Some path ->
            OutputFile.resolve repo.Root path
            |> Result.map Some
            |> Result.mapError (fun reason -> $"--output {path} {reason}")

    let plan repo head =
        let settings =
            { Settings.defaults with
                Scope = scope
                AcceptConfigChange = args.Contains Accept_Config_Change
            }

        ConfigFile.load settings repo head (args.TryGetResult Config)
        |> sync
        |> Result.bind (fun config ->
            if config.Policy.Rules.ContainsKey Policy.guardRule then
                err.WriteLine(
                    $"change-guard: {Policy.guardRule} cannot be changed; what the configuration says about it has no effect"
                )

            findOutput repo
            |> Result.map (fun output ->
                {
                    Repo = repo
                    Config = config
                    Output = output
                }))

    /// The configuration must not have an effect when its change is not reported.
    let checkConfig (plan: Plan) (changes: Model.ChangeSet) (findings: Finding list) =
        match plan.Config.Source with
        | Some source when
            not plan.Config.Settings.AcceptConfigChange
            && not (findings |> List.exists (fun f -> f.RuleId = Policy.guardRule))
            ->
            ConfigFile.isUnchanged plan.Repo changes.BaseSha source
            |> sync
            |> Result.bind (fun same ->
                if same then
                    Ok findings
                else
                    Result.Error $"{source.Path.Value}: changed, but git did not report the change")
        | _ -> Ok findings

    let report (plan: Plan) (changes: Model.ChangeSet) (findings: Finding list) =
        let findings, allowed = findings |> Policy.apply plan.Config.Policy

        let info: Report.ReportInfo =
            {
                Version = version ()
                Since = since
                BaseSha = changes.BaseSha
                HeadSha = changes.HeadSha
                Allowed = allowed
            }

        let text =
            match args.GetResult(Format, Text) with
            | Text -> Report.text (unicode && plan.Output.IsNone) info findings
            | Json -> Report.json info findings
            | Sarif -> Report.sarif info findings

        let failing (f: Finding) =
            match args.GetResult(Fail_On, FailOn.Error), f.Severity with
            | _, Severity.Error -> true
            | FailOn.Warning, Severity.Warning -> true
            | _ -> false

        let exitCode = if List.exists failing findings then 1 else 0

        match plan.Output with
        | None ->
            out.Write text
            Ok exitCode
        | Some path ->
            OutputFile.write path text
            |> Result.map (fun () ->
                // So that the log of a run says why it failed.
                err.Write(Report.summary info findings)
                exitCode)
            |> Result.mapError (fun reason -> $"cannot write {path}: {reason}")

    let result =
        checkScope ()
        |> Result.bind (fun () -> Git.openRepo directory |> sync |> Result.mapError Git.describe)
        |> Result.bind (fun repo ->
            resolveHead repo
            |> Result.bind (fun head -> plan repo head |> Result.map (fun p -> p, head)))
        |> Result.bind (fun (plan, head) ->
            Collect.run plan.Config.Settings Rules.scannerFor plan.Repo since head
            |> sync
            |> Result.mapError Collect.describe
            |> Result.bind (fun changes ->
                Rules.evaluate changes
                |> checkConfig plan changes
                |> Result.bind (report plan changes)))

    match result with
    | Ok exitCode -> exitCode
    | Result.Error message ->
        err.WriteLine("change-guard: " + AgentGates.Core.Text.sanitizeForTerminal message)
        2

let private listRules (out: TextWriter) : int =
    for rule in Rules.all do
        out.Write($"{rule.Id}  {(Report.severityName rule.Severity).PadRight 7}  {RuleDocs.title rule.Id}\n")

    0

let private explain (out: TextWriter) (err: TextWriter) (id: string) : int =
    match RuleDocs.tryFind id with
    | Some text ->
        out.Write text
        0
    | None ->
        err.WriteLine(
            $"change-guard: there is no rule '{AgentGates.Core.Text.sanitizeForTerminal id}'; --list-rules shows them all"
        )

        2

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
        elif results.Contains List_Rules then
            listRules out
        elif results.Contains Explain then
            explain out err (results.GetResult Explain)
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
    let out, err = OutputFile.standardStreams ()

    try
        runWith (consoleShowsUnicode ()) out err argv
    with ex ->
        err.WriteLine("change-guard: " + Text.sanitizeForTerminal ex.Message)
        2
