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

/// The source files of a project in the copy, with their paths from its top and their texts.
let private readSources (copy: string) (exclude: Globs.Globs) (project: Projects.Project) =
    try
        project.Files
        // Signatures have no code.
        |> List.filter (fun file -> Path.GetExtension(file).ToLowerInvariant() = ".fs")
        // Those of packages are not of the repository.
        |> List.choose (fun file -> Paths.toRepoPath copy file |> Result.toOption)
        |> List.filter (fun path -> not (Globs.isMatch exclude path.Value))
        |> List.map (fun path -> path.Value, File.ReadAllText(Path.Combine(copy, path.Value)))
        |> Ok
    with
    | :? IOException
    | :? UnauthorizedAccessException as e -> Error e.Message

/// A mutant on one line.
let private describe (mutant: Mutant) : string =
    let place = $"{mutant.File}:{mutant.Span.Line}:{mutant.Span.Column + 1}"
    let original = Text.normalizeWhitespace mutant.Original

    match mutant.Status with
    | Ignored reason -> $"{place} {mutant.Mutator}: {original} (ignored: {reason})"
    | CompileError -> $"{place} {mutant.Mutator}: {original} → {mutant.Replacement} (does not compile)"
    | _ -> $"{place} {mutant.Mutator}: {original} → {mutant.Replacement}"

let private printLine (writer: TextWriter) (text: string) =
    writer.Write(Text.sanitizeForTerminal text + "\n")

let private listMutants (out: TextWriter) (mutants: Mutant list) =
    for mutant in mutants do
        printLine out (describe mutant)

    let count status = (List.filter status mutants).Length
    let errors = count (fun m -> m.Status = CompileError)

    let ignored =
        count (fun m ->
            match m.Status with
            | Ignored _ -> true
            | _ -> false)

    let compiled = if errors = 0 then "" else $", {errors} that do not compile"
    printLine out $"{mutants.Length} mutants, {ignored} of them ignored{compiled}"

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

            match project, tests, mutators, exclude, host.Directory with
            | Error reason, _, _, _, _
            | _, Error reason, _, _, _
            | _, _, Error reason, _, _
            | _, _, _, Error reason, _
            | _, _, _, _, Error reason -> return Error reason
            | Ok project, Ok tests, Ok mutators, Ok exclude, Ok parent ->
                let! cancel = Async.CancellationToken
                let warn text = printLine err $"fsmutate: {text}"

                return!
                    Workspace.withCopy parent warn (args.Contains Keep_Temp) repo (fun copy ->
                        async {
                            let path = Path.Combine(copy, project)
                            let! project = Projects.read path

                            let found =
                                project
                                |> Result.bind (fun project ->
                                    readSources copy exclude project
                                    |> Result.bind (fun sources ->
                                        Discover.run cancel mutators project.Defines sources
                                        |> Result.map (fun mutants -> sources, mutants)))

                            let! mutants =
                                match found with
                                | Error reason -> async.Return(Error reason)
                                | Ok(_, mutants) when args.Contains Dry_Run -> async.Return(Ok mutants)
                                | Ok(sources, mutants) ->
                                    let tests = tests |> List.map (fun test -> Path.Combine(copy, test))
                                    Build.run copy path tests sources mutants

                            return
                                mutants
                                |> Result.map (fun mutants ->
                                    listMutants out mutants
                                    0)
                        })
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
                printLine err $"fsmutate: {message}"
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
