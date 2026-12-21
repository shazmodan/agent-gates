/// A whole run: from the repository to the mutants with their statuses.
module AgentGates.FsMutate.Analysis

open System
open System.IO
open AgentGates.Core
open AgentGates.FsMutate.Model

type Options =
    {
        /// From the top of the repository.
        Project: string
        Tests: string list
        Mutators: Mutators.Mutator list
        Exclude: Globs.Globs
        /// Only what changed since it split from this commit or branch, with what is not committed.
        Since: string option
        /// None lists the mutants only.
        Run: Runner.Options option
        /// The directory for the copies.
        Copies: string
        Keep: bool
    }

/// The source files of the project, with their paths and texts, and the mutants with their statuses.
type Outcome =
    {
        Sources: (string * string) list
        Mutants: Mutant list
    }

/// What happens during a run.
type Events =
    {
        Warn: string -> unit
        /// Called before the tests of a mutant run, from any thread.
        Started: Mutant -> unit
    }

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

let rec private readAllTests (copy: string) (paths: string list) (found: Projects.TestProject list) =
    async {
        match paths with
        | [] -> return Ok(List.rev found)
        | path :: others ->
            match! Projects.readTests copy path with
            | Error reason -> return Error reason
            | Ok project -> return! readAllTests copy others (project :: found)
    }

/// The lines of a file that are not in the base.
type private Changed =
    | All
    | Lines of Set<int>

/// The changed files, and the lines in them.
let private changesSince (repo: Git.Repo) (since: string) : Async<Result<(string * Changed) list, string>> =
    async {
        let! baseSha = Git.mergeBase repo since "HEAD"

        let! diff =
            match baseSha with
            | Error e -> async.Return(Error e)
            | Ok sha -> Git.unifiedDiff repo sha None []

        let! untracked = Git.untrackedFiles repo

        return
            match diff, untracked with
            | Error e, _
            | _, Error e -> Error(Git.describe e)
            | Ok diff, Ok untracked ->
                Diff.parse diff
                |> Result.map (fun changes ->
                    (changes |> List.map (fun change -> change.Path, Lines change.AddedLines))
                    @ (untracked |> List.map (fun path -> path.Value, All)))
    }

/// Finds out whether a mutant is on a line that changed.
let private changedIn (changes: (string * Changed) list) : Mutant -> bool =
    // There a project can write a name in another case than git does.
    let ignoresCase = OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()

    let keyOf (path: string) =
        if ignoresCase then path.ToUpperInvariant() else path

    let byPath =
        changes |> List.map (fun (path, changed) -> keyOf path, changed) |> Map.ofList

    fun mutant ->
        match Map.tryFind (keyOf mutant.File) byPath with
        | Some All -> true
        | Some(Lines lines) -> seq { mutant.Span.Line .. mutant.Span.EndLine } |> Seq.exists lines.Contains
        | None -> false

/// Builds and runs the tests for mutants that were found.
let private test options run (events: Events) copy project sources mutants =
    async {
        let paths = options.Tests |> List.map (fun test -> Path.Combine(copy, test))

        match! Build.run copy project paths sources mutants with
        | Error reason -> return Error reason
        | Ok mutants ->
            match! readAllTests copy paths [] with
            | Error reason -> return Error reason
            | Ok projects -> return! Runner.run run events.Warn events.Started projects mutants
    }

let private analyze (options: Options) (events: Events) (repo: Git.Repo) (select: Mutant -> bool) =
    Workspace.withCopy options.Copies events.Warn options.Keep repo (fun copy ->
        async {
            let! cancel = Async.CancellationToken
            let path = Path.Combine(copy, options.Project)
            let! project = Projects.read path

            let found =
                project
                |> Result.bind (fun project ->
                    readSources copy options.Exclude project
                    |> Result.bind (fun sources ->
                        Discover.run cancel options.Mutators project.Defines sources
                        |> Result.map (fun mutants -> sources, mutants |> List.filter select)))

            let! mutants =
                match found, options.Run with
                | Error reason, _ -> async.Return(Error reason)
                | Ok(sources, mutants), Some run when mutants |> List.exists (fun m -> m.Status = Pending) ->
                    test options run events copy path sources mutants
                | Ok(_, mutants), _ -> async.Return(Ok mutants)

            return
                match found, mutants with
                | Error reason, _
                | _, Error reason -> Error reason
                | Ok(sources, _), Ok mutants -> Ok { Sources = sources; Mutants = mutants }
        })

let run (options: Options) (events: Events) (repo: Git.Repo) : Async<Result<Outcome, string>> =
    async {
        let! changes =
            match options.Since with
            | None -> async.Return(Ok None)
            | Some since ->
                async {
                    let! changes = changesSince repo since
                    return changes |> Result.map Some
                }

        match changes with
        | Error reason -> return Error reason
        | Ok changes ->
            let select = changes |> Option.map changedIn |> Option.defaultValue (fun _ -> true)

            return! analyze options events repo select
    }
