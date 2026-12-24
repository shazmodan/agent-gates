/// Command-line entry point for gate.
module AgentGates.Gate.Cli

open System
open System.Collections.Generic
open System.IO
open System.Threading
open Argu
open AgentGates.Core
open AgentGates.Gate.Config
open AgentGates.Gate.Step

/// Values of `--format`.
type OutputFormat =
    | Text
    | Agent
    | Sarif
    | Markdown

/// Arguments of `gate init`.
type InitArguments =
    | Solution of path: string
    | Force
    | [<CustomCommandLine "--fsharp-analyzers">] Fsharp_Analyzers

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Solution _ -> "solution or project to build, from the top of the repository."
            | Force -> "replace a gate.json that is there."
            | Fsharp_Analyzers ->
                $"install the tool fsharp-analyzers {AnalyzerSetup.toolVersion}, add {FSharpAnalyzersStep.package} {AnalyzerSetup.packageVersion} to an F# project, and write the step for them."

/// Command-line arguments.
type Arguments =
    | Fast
    | Full
    | Since of ref: string
    | Format of OutputFormat
    | Output of path: string
    | Only of stepId: string
    | [<CustomCommandLine "--no-baseline">] No_Baseline
    | [<CustomCommandLine "--refresh-baseline">] Refresh_Baseline
    | [<CustomCommandLine "--max-findings">] Max_Findings of count: int
    | Config of path: string
    | [<CustomCommandLine "--accept-gate-change">] Accept_Gate_Change
    | Version
    | [<CliPrefix(CliPrefix.None); SubCommand>] Doctor
    | [<CliPrefix(CliPrefix.None)>] Explain of ruleId: string
    | [<CliPrefix(CliPrefix.None)>] Init of ParseResults<InitArguments>

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Fast -> "run the steps for every iteration (default)."
            | Full -> "run the steps for work that is done."
            | Since _ -> "base ref; its merge-base with HEAD is used (default: 'since' in gate.json, or main)."
            | Format _ -> "output format; agent is compact JSON (default: text)."
            | Output _ ->
                "write the report to this file, relative to the current directory, instead of the standard output."
            | Only _ -> "run only this step, in any mode; repeatable. What it depends on is not run."
            | No_Baseline ->
                "do not run steps on the base to know what is old; only findings on changed lines count as new."
            | Refresh_Baseline -> "run steps on the base again, also when their results are known from an earlier run."
            | Max_Findings _ -> "most regressions to list (default: 50)."
            | Config _ ->
                "configuration file, relative to the current directory (default: gate.json at the top of the repository)."
            | Accept_Gate_Change ->
                "a person confirms that files which decide what the gate runs, such as gate.json, changed; turns GATE003 and CG091 off."
            | Version -> "print the version and exit."
            | Doctor -> "look for what keeps the gate from working, such as a tool that is not installed."
            | Explain _ -> "print the text about a rule, such as GATE010 or CG001."
            | Init _ -> "write a first gate.json for the repository."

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

/// Reads the file from `--config`, or the one at the top of the repository. The latter must not be a link: a
/// person chose the former, but the repository decides where a link leads.
let private readConfig (root: string) (chosen: string option) : Result<GateConfig * string, string> =
    let path = chosen |> Option.defaultValue (Path.Combine(root, defaultName))

    let result =
        try
            let info = FileInfo path

            if chosen.IsNone && not (isNull info.LinkTarget) then
                Error "is a symbolic link"
            elif not info.Exists then
                Error "there is no such file"
            // Also what is no ordinary file, such as a pipe, which would wait for ever.
            elif info.Length = 0L then
                Error "is empty"
            else
                readText path
                |> Result.bind (fun text -> parse text |> Result.map (fun config -> config, text))
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? ArgumentException
        | :? NotSupportedException as ex -> Error ex.Message

    result |> Result.mapError (fun reason -> $"{path}: {reason}")

/// What changed since the base, before a step can change anything.
let private findChanges (repo: Git.Repo) (since: string) : Async<Result<string * Classify.Changes, string>> =
    async {
        match! Git.mergeBase repo since "HEAD" with
        | Error e -> return Error(Git.describe e)
        | Ok baseSha ->
            let! hidden = Git.hiddenFiles repo
            let! diff = Git.unifiedDiff repo baseSha None []
            let! untracked = Git.untrackedFiles repo

            match hidden, diff, untracked with
            | Error e, _, _
            | _, Error e, _
            | _, _, Error e -> return Error(Git.describe e)
            | Ok(first :: _), _, _ ->
                return
                    Error(
                        $"git was told to ignore changes of tracked files, such as {first}; "
                        + "undo that with git update-index --no-skip-worktree --no-assume-unchanged"
                    )
            | Ok [], Ok diff, Ok untracked ->
                return
                    Diff.parse diff
                    |> Result.map (fun diff ->
                        baseSha, Classify.changesOf GateFiles.ignoreCase diff (untracked |> List.map _.Value))
    }

/// What a run needs, when everything that the person gave can be used.
type private Plan =
    {
        Repo: Git.Repo
        Mode: Mode
        Config: GateConfig
        /// The text of the configuration.
        ConfigText: string
        Steps: Step list
        /// The base that the person gave.
        Since: string option
        BaseSha: string
        Changes: Classify.Changes
        MaxFindings: int
        Output: string option
        AcceptGateChange: bool
        UseBaseline: bool
        RefreshBaseline: bool
        /// What the check of the gate's own files says, from before the steps.
        GateFiles: StepResult option
        /// The program and first arguments that run the analyzers for F#.
        Analyzers: string * string list
        /// The program and first arguments that run Sightlines.
        Sightlines: string * string list
        /// The program and first arguments that run fsmutate.
        Fsmutate: string * string list
        /// The program and first arguments that run Stryker.
        Stryker: string * string list
        /// The text of the models of the base, by the id of the step that made them.
        Models: Dictionary<string, string>
    }

    member plan.Root = Git.repoRoot plan.Repo

/// The coverage that each test step of this run read. A report of an earlier run is never used.
type private Coverages = Dictionary<string, Result<DiffCoverage.Coverage, string>>

let private runTests (plan: Plan) (coverages: Coverages) (step: Step) : Async<StepResult> =
    async {
        let isBuilt =
            plan.Steps
            |> List.exists (fun other -> other.Work = Builtin Build && List.contains other.Id step.DependsOn)

        let needsCoverage =
            plan.Steps
            |> List.exists (fun other -> other.Work = Builtin DiffCoverage && List.contains step.Id other.DependsOn)

        let isChanged path =
            (Classify.addedLines plan.Changes path).IsSome

        let! result, coverage =
            TestStep.run plan.Root plan.Config.Solution isBuilt (if needsCoverage then Some isChanged else None) step

        coverages[step.Id] <- coverage
        return result
    }

let private runDiffCoverage (plan: Plan) (coverages: Coverages) (step: Step) : StepResult =
    let found =
        step.DependsOn
        |> List.distinct
        |> List.choose (fun id ->
            match coverages.TryGetValue id with
            | true, coverage -> Some coverage
            | _ -> None)

    let threshold =
        step.Threshold |> Option.defaultValue plan.Config.Policy.DiffCoverage

    TestStep.diffCoverage plan.Changes threshold found step

let private runStep (plan: Plan) (coverages: Coverages) (step: Step) : Async<StepResult> =
    match step.Work with
    | Command command -> CommandStep.run plan.Root step command
    | Builtin Build -> BuildStep.run plan.Root plan.Config.Solution step
    | Builtin Builtin.Format -> FormatStep.run plan.Repo plan.Config.Solution step
    | Builtin ChangeGuard ->
        ChangeGuardStep.run
            ChangeGuardStep.installed
            plan.Repo
            plan.Since
            plan.Config.Policy.FailOn
            plan.AcceptGateChange
            step
    | Builtin Test -> runTests plan coverages step
    | Builtin DiffCoverage -> async.Return(runDiffCoverage plan coverages step)
    | Builtin NugetAudit -> NugetAuditStep.run NugetAuditStep.installed plan.Root plan.Config.Solution step
    | Builtin(FSharpAnalyzers analyzers) ->
        FSharpAnalyzersStep.run plan.Analyzers plan.Root plan.Repo plan.Config.Solution analyzers step
    | Builtin(CSharpComplexity measures) -> CSharpComplexityStep.run plan.Repo measures step
    | Builtin SightlinesDiff ->
        let isChanged path =
            (Classify.addedLines plan.Changes path).IsSome

        let model =
            match plan.Models.TryGetValue step.Id with
            | true, path -> Some path
            | false, _ -> None

        SightlinesStep.run plan.Sightlines plan.Root plan.Config.Solution plan.Config.Policy.FailOn isChanged model step
    | Builtin(Builtin.Fsmutate mutation) ->
        let threshold =
            step.Threshold |> Option.defaultValue plan.Config.Policy.MutationScore

        FsmutateStep.run plan.Fsmutate plan.Root plan.BaseSha threshold mutation step
    | Builtin(Builtin.Stryker mutation) ->
        let threshold =
            step.Threshold |> Option.defaultValue plan.Config.Policy.MutationScore

        StrykerStep.run plan.Stryker plan.Root plan.Changes threshold mutation step

/// Runs a step in the working tree of the base.
let private runStepOnBase (plan: Plan) (tree: Git.Repo) (step: Step) : Async<StepResult> =
    let root = Git.repoRoot tree

    match step.Work with
    | Command command -> CommandStep.run root step command
    | Builtin Build -> BuildStep.run root plan.Config.Solution step
    | Builtin Builtin.Format -> FormatStep.run tree plan.Config.Solution step
    | Builtin NugetAudit -> NugetAuditStep.run NugetAuditStep.installed root plan.Config.Solution step
    | Builtin(FSharpAnalyzers analyzers) ->
        FSharpAnalyzersStep.run plan.Analyzers plan.Root tree plan.Config.Solution analyzers step
    | Builtin(CSharpComplexity measures) -> CSharpComplexityStep.run tree measures step
    | Builtin SightlinesDiff -> SightlinesStep.runOnBase plan.Sightlines root plan.Config.Solution step
    | Builtin _ -> async.Return(failed step.Id "it does not run on the base" [])

type private Baselines = Map<string, Baseline.StepBaseline>

/// None when no step has a baseline.
let private findBaselines
    (cacheDirectory: Result<string, string>)
    (plan: Plan)
    : Async<Result<Baselines option, string>> =
    async {
        if not (plan.UseBaseline && plan.Steps |> List.exists Baseline.hasBaseline) then
            return Ok None
        else
            match cacheDirectory with
            | Error reason -> return Error reason
            | Ok directory ->
                let! found =
                    Baseline.run
                        {
                            Directory = directory
                            Repo = plan.Repo
                            BaseSha = plan.BaseSha
                            ConfigText = plan.ConfigText
                            Refresh = plan.RefreshBaseline
                            RunStep = runStepOnBase plan
                            Models = plan.Models
                        }
                        plan.Steps

                let follow = Classify.followRename plan.Root plan.Changes

                return
                    match found with
                    | Error reason -> Error $"{reason} (--no-baseline runs without the base)"
                    | Ok found ->
                        Ok(Some(found |> Map.map (fun _ baseline -> baseline |> Result.map (List.map follow))))
    }

let private isAudit (plan: Plan) (id: string) =
    plan.Steps
    |> List.exists (fun step -> step.Id = id && step.Work = Builtin NugetAudit)

let private describeClassification (plan: Plan) (baselines: Baselines option) : string =
    let isCompared id =
        match baselines |> Option.bind (Map.tryFind id) with
        | Some(Ok _) -> true
        | _ -> false

    let notCompared = plan.Steps |> List.map _.Id |> List.filter (isCompared >> not)

    let everything = notCompared |> List.filter (isAudit plan) |> Report.everythingIsNew

    match baselines with
    | None -> Report.withoutBaseline + everything
    | Some baselines ->
        let byLines =
            plan.Steps
            |> List.filter (fun step ->
                match step.Work with
                | Command command -> command.Sarif.IsSome
                | Builtin Build
                | Builtin Builtin.Format
                | Builtin SightlinesDiff
                | Builtin(FSharpAnalyzers _)
                | Builtin(CSharpComplexity _) -> true
                | Builtin _ -> false)
            |> List.map _.Id
            |> List.filter (isCompared >> not)

        let failures =
            baselines
            |> Map.toList
            |> List.choose (fun (id, baseline) ->
                match baseline with
                | Ok _ -> None
                | Error reason -> Some(id, reason))

        Report.withBaseline byLines failures + everything

let private resolveOutput root path =
    OutputFile.resolve root path
    |> Result.mapError (fun reason -> $"{path} {reason}")

/// What the tool gets from the system that it runs on.
type Host =
    {
        /// The directory for the results of the base.
        CacheDirectory: Result<string, string>
        /// The file for the summary of a GitHub workflow.
        StepSummary: string option
        /// The program and first arguments that run the analyzers for F#.
        Analyzers: string * string list
        /// The program and first arguments that run Sightlines.
        Sightlines: string * string list
        /// The program and first arguments that run fsmutate.
        Fsmutate: string * string list
        /// The program and first arguments that run Stryker.
        Stryker: string * string list
    }

/// Checks everything before a step runs.
let private makePlan (host: Host) (directory: string) (args: ParseResults<Arguments>) : Async<Result<Plan, string>> =
    async {
        let mode = if args.Contains Full then Mode.Full else Mode.Fast
        let maxFindings = args.GetResult(Max_Findings, 50)

        if args.Contains Full && args.Contains Fast then
            return Error "use either --fast or --full"
        elif args.Contains No_Baseline && args.Contains Refresh_Baseline then
            return Error "use either --no-baseline or --refresh-baseline"
        elif maxFindings < 0 then
            return Error "--max-findings must be 0 or more"
        else
            match! Git.openRepo directory with
            | Error e -> return Error(Git.describe e)
            | Ok repo ->
                let root = Git.repoRoot repo

                let output =
                    match args.TryGetResult Output with
                    | None -> Ok None
                    | Some path -> resolveOutput root path |> Result.map Some

                let steps =
                    readConfig root (args.TryGetResult Config)
                    |> Result.bind (fun (config, text) ->
                        Runner.select mode (args.GetResults Only) config.Steps
                        |> Result.map (fun steps -> config, text, steps))

                match output, steps with
                | Error reason, _
                | _, Error reason -> return Error reason
                | Ok output, Ok(config, configText, steps) ->
                    let! changes = findChanges repo (args.GetResult(Since, config.Since))

                    let accept = args.Contains Accept_Gate_Change

                    let! gateFiles =
                        async {
                            let! found = GateFiles.check repo (args.TryGetResult Since)

                            return
                                match found with
                                | Ok found when accept -> Ok(Option.map GateFiles.accepted found)
                                // Without a base, what is accepted cannot be listed.
                                | Error(ChangeGuardStep.NoBase reason) when accept ->
                                    Ok(Some(GateFiles.notChecked reason))
                                | Ok found -> Ok found
                                | Error problem -> Error(ChangeGuardStep.describeProblem problem)
                        }

                    return
                        changes
                        |> Result.bind (fun changes -> gateFiles |> Result.map (fun files -> changes, files))
                        |> Result.map (fun ((baseSha, changes), gateFiles) ->
                            {
                                Repo = repo
                                Mode = mode
                                Config = config
                                ConfigText = configText
                                Since = args.TryGetResult Since
                                Steps = steps
                                BaseSha = baseSha
                                Changes = changes
                                MaxFindings = maxFindings
                                Output = output
                                AcceptGateChange = accept
                                UseBaseline = not (args.Contains No_Baseline)
                                RefreshBaseline = args.Contains Refresh_Baseline
                                GateFiles = gateFiles
                                Analyzers = host.Analyzers
                                Sightlines = host.Sightlines
                                Fsmutate = host.Fsmutate
                                Stryker = host.Stryker
                                Models = Dictionary()
                            })
    }

/// Adds the report to the summary of a GitHub workflow. It is for reading only, so a problem fails nothing.
let private addToSummary (err: TextWriter) (summary: string option) (report: Report.GateReport) =
    match summary with
    | None -> ()
    | Some path ->
        try
            File.AppendAllText(path, Report.markdown report + "\n")
        with
        | :? IOException
        | :? UnauthorizedAccessException
        | :? ArgumentException
        | :? NotSupportedException as ex ->
            err.WriteLine(
                "gate: cannot write the summary: "
                + AgentGates.Core.Text.sanitizeForTerminal ex.Message
            )

/// Runs the steps and writes the reports; gives the exit code.
let private runSteps
    (summary: string option)
    (out: TextWriter)
    (err: TextWriter)
    (format: OutputFormat)
    (plan: Plan)
    (baselines: Baselines option)
    : Async<Result<int, string>> =
    async {
        let! results = plan.Steps |> Runner.run (runStep plan (Coverages()))
        let results = Option.toList plan.GateFiles @ results
        let redact = Redact.forThisProcess ()

        // The message of an unexpected error did not go through the step.
        let results =
            results
            |> List.map (fun result ->
                match result.Outcome with
                | Failed(reason, output) ->
                    { result with
                        Outcome = Failed(redact reason, output)
                    }
                | Finished
                | Skipped _ -> result)

        let report: Report.GateReport =
            {
                Mode = plan.Mode
                BaseSha = plan.BaseSha
                Classification = describeClassification plan baselines |> redact
                Steps = results
                Findings =
                    results
                    |> Report.classifyAll (fun step findings ->
                        match baselines |> Option.bind (Map.tryFind step) with
                        | Some(Ok before) -> Classify.byBaseline plan.Changes before findings
                        | _ when isAudit plan step -> findings |> List.map (fun f -> f, Classify.New)
                        | Some(Error _)
                        | None -> findings |> List.map (fun f -> f, Classify.byLines plan.Changes f))
                    |> List.map (Report.redactPlace redact)
                MaxFindings = plan.MaxFindings
            }

        let rendered =
            match format with
            | Text -> Report.text report
            | Agent -> Report.agent report
            | Sarif -> Report.sarif report
            | Markdown -> Report.markdown report

        addToSummary err summary report

        // The steps ran code of the repository, so what is there is checked again.
        let write path text =
            resolveOutput plan.Root path
            |> Result.bind (fun path ->
                OutputFile.write path text
                |> Result.mapError (fun reason -> $"cannot write {path}: {reason}"))

        return
            OutputDirectory.create plan.Root
            |> Result.bind (fun directory -> write (Path.Combine(directory, "last.sarif")) (Report.sarif report))
            |> Result.bind (fun () ->
                match plan.Output with
                | Some path -> write path rendered
                | None ->
                    out.Write rendered
                    Ok())
            |> Result.map (fun () -> if Report.passes report then 0 else 1)
    }

/// Runs a command that is not the gate itself.
let private runCommand (host: Host) directory (out: TextWriter) (args: ParseResults<Arguments>) =
    async {
        match args.TryGetResult Explain |> Option.bind Hints.document with
        // It needs no repository.
        | Some text ->
            out.Write text
            return Ok 0
        | None ->

            match! Git.openRepo directory with
            | Error e -> return Error(Git.describe e)
            | Ok repo ->
                let root = Git.repoRoot repo

                match args.TryGetResult Explain, args.TryGetResult Init with
                | Some id, _ ->
                    let! text = Explain.run ChangeGuardStep.installed root id

                    return
                        text
                        |> Result.map (fun text ->
                            for line in AgentGates.Core.Text.splitLines (text.TrimEnd()) do
                                out.Write(AgentGates.Core.Text.sanitizeForTerminal line + "\n")

                            0)
                | None, Some options ->
                    let init =
                        if options.Contains Fsharp_Analyzers then
                            Init.runWithAnalyzers (AnalyzerSetup.hostFor root)
                        else
                            Init.run (Tools.find root)

                    let! lines = init repo (options.TryGetResult Solution) (options.Contains Force)

                    return
                        lines
                        |> Result.map (fun lines ->
                            for line in lines do
                                out.Write(AgentGates.Core.Text.sanitizeForTerminal line + "\n")

                            0)
                | None, None ->
                    let config = readConfig root (args.TryGetResult Config) |> Result.map fst
                    let! checks = Doctor.run (Tools.find root) host.CacheDirectory repo config
                    let text, isGood = Doctor.report checks
                    out.Write text
                    return Ok(if isGood then 0 else 2)
    }

/// Looks at the base first, so that no code of the change ran before.
let private runPlan (host: Host) (out: TextWriter) (err: TextWriter) (format: OutputFormat) (plan: Plan) =
    async {
        match! findBaselines host.CacheDirectory plan with
        | Error reason -> return Error reason
        | Ok baselines -> return! runSteps host.StepSummary out err format plan baselines
    }

/// Runs the tool for the repository of a directory until it is cancelled, writing to `out` and `err`, and
/// returns the process exit code.
let runWith
    (host: Host)
    (directory: string)
    (cancel: CancellationToken)
    (out: TextWriter)
    (err: TextWriter)
    (argv: string array)
    : int =
    let parser = ArgumentParser.Create<Arguments>(programName = "dotnet gate")

    try
        let args = parser.ParseCommandLine(argv, raiseOnUsage = false)

        if args.IsUsageRequested then
            out.WriteLine(parser.PrintUsage())
            0
        elif args.Contains Version then
            out.WriteLine(AgentGates.Core.Version.informationalVersion typeof<Arguments>.Assembly)
            0
        else
            let isCommand argument =
                match argument with
                | Doctor
                | Explain _
                | Init _ -> true
                | _ -> false

            let all = args.GetAllResults()

            let work =
                async {
                    if all |> List.exists isCommand then
                        let isAlone =
                            all
                            |> List.forall (fun argument ->
                                match argument with
                                | Config _ -> args.Contains Doctor
                                | other -> isCommand other)

                        if isAlone && (all |> List.filter isCommand).Length = 1 then
                            return! runCommand host directory out args
                        else
                            return Error "init, explain and doctor take no options of a run"
                    else

                        match! makePlan host directory args with
                        | Error message -> return Error message
                        | Ok plan ->
                            match OutputDirectory.lockFor plan.Root with
                            | Error message -> return Error message
                            | Ok otherRunsWait ->
                                use _ = otherRunsWait
                                return! runPlan host out err (args.GetResult(Format, Text)) plan
                }

            match Async.RunSynchronously(work, cancellationToken = cancel) with
            | Ok exitCode -> exitCode
            | Error message ->
                err.WriteLine("gate: " + AgentGates.Core.Text.sanitizeForTerminal message)
                2
    with :? ArguParseException as ex ->
        for line in AgentGates.Core.Text.splitLines ex.Message do
            err.WriteLine(AgentGates.Core.Text.sanitizeForTerminal line)

        2

/// `runWith` with the directory of the user and the environment.
let runIn (directory: string) (cancel: CancellationToken) (out: TextWriter) (err: TextWriter) (argv: string array) =
    let host =
        {
            CacheDirectory = Baseline.defaultDirectory ()
            StepSummary =
                match Environment.GetEnvironmentVariable "GITHUB_STEP_SUMMARY" with
                | null
                | "" -> None
                | path -> Some path
            Analyzers = FSharpAnalyzersStep.installed
            Sightlines = SightlinesStep.installed
            Fsmutate = FsmutateStep.installed
            Stryker = StrykerStep.installed
        }

    runWith host directory cancel out err argv

/// Runs the tool, writing to `out` and `err`, and returns the process exit code.
let run (out: TextWriter) (err: TextWriter) (argv: string array) : int =
    runIn (Directory.GetCurrentDirectory()) CancellationToken.None out err argv

[<EntryPoint>]
let main argv =
    let out, err = OutputFile.standardStreams ()
    use cancellation = new CancellationTokenSource()

    // The programs of the steps are stopped before this one ends.
    Console.CancelKeyPress.Add(fun e ->
        e.Cancel <- true
        cancellation.Cancel())

    try
        runIn (Directory.GetCurrentDirectory()) cancellation.Token out err argv
    with
    | :? OperationCanceledException ->
        err.WriteLine "gate: cancelled"
        2
    | ex ->
        err.WriteLine("gate: " + AgentGates.Core.Text.sanitizeForTerminal ex.Message)
        2
