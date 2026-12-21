/// The command line of `dotnet fsmutate`.
module AgentGates.FsMutate.Cli

open System
open System.IO
open System.Threading
open Argu
open AgentGates.Core
open AgentGates.FsMutate.Model

type private Arguments =
    | [<Unique>] Project of path: string
    | Tests of path: string
    | [<Unique>] Mutators of ids: string
    | Exclude of glob: string
    | [<Unique>] Concurrency of count: int
    | [<Unique>] Timeout_Factor of factor: float
    | [<Unique>] Runner of kind: string
    | [<Unique>] Dry_Run
    | [<Unique>] Keep_Temp
    | [<Unique>] Version

    interface IArgParserTemplate with
        member this.Usage =
            match this with
            | Project _ -> "the project with the code to change (.fsproj)."
            | Tests _ -> "a project with tests of that code (.fsproj). Repeatable."
            | Mutators _ ->
                let ids =
                    Mutators.all
                    |> List.map (fun m -> if m.IsDefault then m.Id else $"{m.Id} (off by default)")
                    |> String.concat ", "

                $"the kinds of changes, separated by commas: {ids}."
            | Exclude _ -> "source files to leave out, such as `src/Generated/**`. Repeatable."
            | Concurrency _ ->
                "how many mutants are tested at the same time (default: half of the processors). They use the same files of the build: with tests that write there, use 1."
            | Timeout_Factor _ ->
                "a mutant can take so many times as long as the tests without one, and five seconds (default: 3)."
            | Runner _ ->
                "how tests run: `exe` starts the program that the project makes, `dotnet-test` works with all, and `auto` (default) takes `exe` for Expecto."
            | Dry_Run -> "list the mutants, and build and run nothing."
            | Keep_Temp -> "keep the temporary copy of the repository, and print where it is."
            | Version -> "print the version and exit."

let private chooseMutators (list: string option) : Result<Mutators.Mutator list, string> =
    match list with
    | None -> Ok(Mutators.all |> List.filter _.IsDefault)
    | Some list ->
        let ids =
            list.Split(',', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
            |> List.ofArray

        let known = Mutators.all |> List.map _.Id

        match ids |> List.tryFind (fun id -> not (List.contains id known)) with
        | Some id ->
            let all = String.concat ", " known
            Error $"--mutators: there is no '{id}'; the mutators are {all}"
        | None when ids.IsEmpty -> Error "--mutators needs at least one"
        | None -> Ok(Mutators.all |> List.filter (fun m -> List.contains m.Id ids))

/// The path of a project from the top of the repository.
let private findProject (root: string) (directory: string) (option: string) (path: string) : Result<string, string> =
    match Paths.findInRepository root (Path.Combine(directory, path)) with
    | None -> Error $"{option}: '{path}' is not in the repository"
    | Some found when not (found.Value.EndsWith(".fsproj", StringComparison.OrdinalIgnoreCase)) ->
        Error $"{option}: '{path}' is no F# project (.fsproj)"
    | Some found when not (File.Exists(Path.Combine(root, found.Value))) -> Error $"{option}: there is no '{path}'"
    | Some found -> Ok found.Value

let private allOrFirstError (results: Result<'a, string> list) : Result<'a list, string> =
    (results, Ok [])
    ||> List.foldBack (fun result all ->
        match result, all with
        | Error reason, _ -> Error reason
        | Ok _, Error reason -> Error reason
        | Ok value, Ok values -> Ok(value :: values))

let private readGlobs (patterns: string list) : Result<Globs.Globs, string> =
    patterns
    |> List.tryPick (fun pattern ->
        match Globs.validate pattern with
        | Error reason -> Some(Error $"--exclude: '{pattern}' {reason}")
        | Ok() -> None)
    |> Option.defaultWith (fun () -> Ok(Globs.create patterns))

let private readRunner (args: ParseResults<Arguments>) : Result<Runner.Options, string> =
    let kind =
        match args.GetResult(Runner, "auto") with
        | "auto" -> Ok Runner.Auto
        | "exe" -> Ok Runner.Exe
        | "dotnet-test" -> Ok Runner.DotnetTest
        | other -> Error $"--runner: there is no '{other}'; use auto, exe or dotnet-test"

    let concurrency =
        args.GetResult(Concurrency, Environment.ProcessorCount / 2 |> max 1 |> min 64)

    let factor = args.GetResult(Timeout_Factor, 3.0)

    match kind with
    | Error reason -> Error reason
    | Ok _ when concurrency < 1 || concurrency > 64 -> Error "--concurrency must be from 1 to 64"
    | Ok _ when not (factor >= 1.0 && factor <= 1000.0) -> Error "--timeout-factor must be from 1 to 1000"
    | Ok kind ->
        Ok
            {
                Kind = kind
                Concurrency = concurrency
                TimeoutFactor = factor
            }

/// A mutant on one line.
let private describe (mutant: Mutant) : string =
    let place = $"{mutant.File}:{mutant.Span.Line}:{mutant.Span.Column + 1}"
    let original = Text.normalizeWhitespace mutant.Original

    let status =
        match mutant.Status with
        | Pending -> ""
        | Killed -> " (killed)"
        | Survived -> " (survived)"
        | Timeout -> " (timeout)"
        | NoCoverage -> " (no coverage)"
        | CompileError -> " (does not compile)"
        | Ignored reason -> $" (ignored: {reason})"

    let change =
        if mutant.Replacement = "" && status.StartsWith " (ignored" then
            original
        else
            $"{original} → {mutant.Replacement}"

    $"{place} {mutant.Mutator}: {change}{status}"

let private printLine (writer: TextWriter) (text: string) =
    writer.Write(Text.sanitizeForTerminal text + "\n")

let private listMutants (out: TextWriter) (mutants: Mutant list) =
    for mutant in mutants do
        printLine out (describe mutant)

    let counts =
        [
            "killed", Killed
            "timeout", Timeout
            "survived", Survived
            "no coverage", NoCoverage
            "do not compile", CompileError
        ]
        |> List.choose (fun (name, status) ->
            match mutants |> List.filter (fun m -> m.Status = status) with
            | [] -> None
            | found -> Some $", {found.Length} {name}")
        |> String.concat ""

    let ignored =
        mutants
        |> List.filter (fun m ->
            match m.Status with
            | Ignored _ -> true
            | _ -> false)

    printLine out $"{mutants.Length} mutants, {ignored.Length} ignored{counts}"

/// What the tool needs of the machine.
type Host =
    {
        /// The directory for the copies, or why there is none.
        Directory: Result<string, string>
    }

let private execute
    (host: Host)
    (directory: string)
    (out: TextWriter)
    (err: TextWriter)
    (args: ParseResults<Arguments>)
    =
    async {
        match! Git.openRepo directory with
        | Error e -> return Error(Git.describe e)
        | Ok repo ->
            let project =
                match args.TryGetResult Project with
                | None -> Error "--project is needed"
                | Some path -> findProject (Git.repoRoot repo) directory "--project" path

            let tests =
                args.GetResults Tests
                |> List.map (findProject (Git.repoRoot repo) directory "--tests")
                |> allOrFirstError
                |> Result.bind (fun tests ->
                    if tests.IsEmpty && not (args.Contains Dry_Run) then
                        Error "--tests is needed, or --dry-run"
                    else
                        Ok tests)

            let mutators = chooseMutators (args.TryGetResult Mutators)
            let exclude = readGlobs (args.GetResults Exclude)

            let runner = readRunner args

            match project, tests, mutators, exclude, runner, host.Directory with
            | Error reason, _, _, _, _, _
            | _, Error reason, _, _, _, _
            | _, _, Error reason, _, _, _
            | _, _, _, Error reason, _, _
            | _, _, _, _, Error reason, _
            | _, _, _, _, _, Error reason -> return Error reason
            | Ok project, Ok tests, Ok mutators, Ok exclude, Ok runner, Ok copies ->
                let options: Analysis.Options =
                    {
                        Project = project
                        Tests = tests
                        Mutators = mutators
                        Exclude = exclude
                        Run = if args.Contains Dry_Run then None else Some runner
                        Copies = copies
                        Keep = args.Contains Keep_Temp
                    }

                let events: Analysis.Events =
                    {
                        Warn = fun text -> printLine err $"fsmutate: {text}"
                        Started = ignore
                    }

                let! mutants = Analysis.run options events repo

                return
                    mutants
                    |> Result.map (fun mutants ->
                        listMutants out mutants
                        0)
    }

/// Runs the tool in a directory until it is cancelled, writing to `out` and `err`, and returns the exit code.
let runIn
    (host: Host)
    (directory: string)
    (cancel: CancellationToken)
    (out: TextWriter)
    (err: TextWriter)
    (argv: string array)
    =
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
            match Async.RunSynchronously(execute host directory out err args, cancellationToken = cancel) with
            | Ok code -> code
            | Error message ->
                for line in Text.splitLines $"fsmutate: {message}" do
                    printLine err line

                2
    with :? ArguParseException as ex ->
        for line in Text.splitLines ex.Message do
            printLine err line

        2

[<EntryPoint>]
let main argv =
    let out, err = OutputFile.standardStreams ()
    use cancellation = new CancellationTokenSource()

    // The copy is removed before this program ends. The second time does not wait for the work to stop.
    Console.CancelKeyPress.Add(fun e ->
        if cancellation.IsCancellationRequested then
            exit 2

        e.Cancel <- true
        cancellation.Cancel())

    try
        runIn { Directory = UserDirectory.find () } (Directory.GetCurrentDirectory()) cancellation.Token out err argv
    with
    | :? OperationCanceledException ->
        printLine err "fsmutate: cancelled"
        2
    | ex ->
        printLine err $"fsmutate: {ex.Message}"
        2
