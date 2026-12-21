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
        /// None lists the mutants only.
        Run: Runner.Options option
        /// The directory for the copies.
        Copies: string
        Keep: bool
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

let run (options: Options) (events: Events) (repo: Git.Repo) : Async<Result<Mutant list, string>> =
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
                        |> Result.map (fun mutants -> sources, mutants)))

            match found, options.Run with
            | Error reason, _ -> return Error reason
            | Ok(_, mutants), None -> return Ok mutants
            | Ok(sources, mutants), Some run -> return! test options run events copy path sources mutants
        })
