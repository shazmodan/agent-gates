/// Runs the tests: once without a mutant, once to see which mutants they reach, and then for each of those.
module AgentGates.FsMutate.Runner

open System
open System.IO
open AgentGates.Core
open AgentGates.FsMutate.Model

/// How tests are run.
type Kind =
    /// Expecto programs with `Exe`, and all others with `DotnetTest`.
    | Auto
    /// The program that the project makes. Much faster.
    | Exe
    | DotnetTest

type Options =
    {
        Kind: Kind
        /// Most mutants whose tests run at the same time.
        Concurrency: int
        /// A run may take so many times as long as the one without a mutant, and five seconds.
        TimeoutFactor: float
    }

/// Longest time for the tests without a mutant.
let private maxBaseline = TimeSpan.FromMinutes 30.0

type private Outcome =
    | Passed of TimeSpan
    | Failed of Process.ProcessResult
    /// It took too long, or wrote without an end.
    | Stopped of string

/// Ends all runs that are not over.
exception private CannotRun of reason: string

/// Whether the tests are run with the program that the project makes.
let isProgram kind (project: Projects.TestProject) =
    match kind with
    | Auto -> project.IsExpectoProgram
    | Exe -> true
    | DotnetTest -> false

let private runTests kind timeout variables (project: Projects.TestProject) : Async<Outcome> =
    async {
        let args =
            if isProgram kind project then
                [ "exec"; project.Assembly ]
            else
                [
                    "test"
                    project.Path
                    "--no-build"
                    "--framework"
                    project.TargetFramework
                    "-nologo"
                ]

        // Where `dotnet test` runs them too.
        let directory = Path.GetDirectoryName project.Assembly

        match! Projects.dotnetWith variables directory timeout args with
        | Ok result when result.ExitCode = 0 -> return Passed result.Duration
        | Ok result -> return Failed result
        | Error(Process.TimedOut _ as e)
        | Error(Process.OutputLimitExceeded _ as e) -> return Stopped(Process.describe e)
        | Error e -> return raise (CannotRun(Process.describe e))
    }

/// Most lines of the tests that are shown when they do not pass.
let private maxShown = 20

/// The time of the tests when they pass, as they have to without a mutant.
let private mustPass kind variables (project: Projects.TestProject) : Async<TimeSpan> =
    async {
        let name = Path.GetFileName project.Path

        match! runTests kind maxBaseline variables project with
        | Passed duration -> return duration
        | Stopped reason -> return raise (CannotRun $"the tests of {name} without a mutant: {reason}")
        | Failed result ->
            let lines =
                Text.splitLines (result.StdOut + "\n" + result.StdErr)
                |> List.filter (fun line -> line.Trim() <> "")
                |> List.map (Text.shorten 300)

            let last =
                lines |> List.skip (max 0 (lines.Length - maxShown)) |> String.concat "\n"

            return
                raise (
                    CannotRun
                        $"the tests of {name} do not pass without a mutant. When they pass in the repository, a file cannot be changed safely (--exclude).\n{last}"
                )
    }

/// Most files that the programs of one test run can write, and the size of the largest one that is read.
let private maxFiles = 10_000

let private maxFileLength = 16L * 1024L * 1024L

/// Reads the ids in the files with a prefix. The tests can write there too: only ordinary files are read, which a pipe
/// (with length 0) or a link is not.
let readReached (directory: string) (prefix: string) : Result<Set<int>, string> =
    try
        let files =
            Directory.EnumerateFiles(directory, prefix + ".*")
            |> Seq.truncate (maxFiles + 1)
            |> Seq.map FileInfo
            |> List.ofSeq

        if files.Length > maxFiles then
            Error $"the tests wrote more than {maxFiles} files about what they reach"
        elif
            files
            |> List.exists (fun file -> not (isNull file.LinkTarget) || file.Length > maxFileLength)
        then
            Error "a file about what the tests reach is a link or too large"
        else
            let ids =
                [
                    for file in files do
                        if file.Length > 0L then
                            for line in File.ReadLines file.FullName do
                                match Int32.TryParse line with
                                | true, id -> id
                                | false, _ -> ()
                ]

            Ok(Set.ofList ids)
    with
    | :? IOException
    | :? UnauthorizedAccessException as e -> Error $"cannot read what the tests reach: {e.Message}"

/// The ids of the mutants that the tests of a project reach.
let private reachedBy kind (directory: string) (project: Projects.TestProject) : Async<Set<int>> =
    async {
        let file = Path.Combine(directory, $"{Guid.NewGuid():N}")
        let! _ = mustPass kind [ "FSMUTATE_COVERAGE", file ] project

        // One of each program. There is none when it reached no mutant.
        match readReached directory (Path.GetFileName file) with
        | Ok ids -> return ids
        | Error reason -> return raise (CannotRun reason)
    }

/// Runs the tests for each mutant that is `Pending`, and gives all with their statuses. `started` is called with each
/// mutant before its tests run, from any thread, and `warn` with what the user should know.
let run
    (options: Options)
    (warn: string -> unit)
    (started: Mutant -> unit)
    (projects: Projects.TestProject list)
    (mutants: Mutant list)
    : Async<Result<Mutant list, string>> =
    let statusOf (reaching: (Projects.TestProject * TimeSpan) list) (mutant: Mutant) =
        async {
            started mutant

            let rec tryNext reaching =
                async {
                    match reaching with
                    | [] -> return Survived
                    | (project: Projects.TestProject, baseline: TimeSpan) :: others ->
                        let timeout = baseline * options.TimeoutFactor + TimeSpan.FromSeconds 5.0

                        match! runTests options.Kind timeout [ "FSMUTATE_ACTIVE", string mutant.Id ] project with
                        | Passed _ -> return! tryNext others
                        | Failed _ -> return Killed
                        | Stopped _ -> return Timeout
                }

            return! tryNext reaching
        }

    let runAll () =
        async {
            let measured = ResizeArray()

            // One after another, so that they do not slow each other down.
            for project in projects do
                let! duration = mustPass options.Kind [] project
                measured.Add(project, duration)

            let reached = ResizeArray()
            // In the directory for temporary files, with a name that the module with the switches accepts.
            let directory = (Directory.CreateTempSubdirectory "fsmutate-").FullName

            try
                for project, duration in measured do
                    let! ids = reachedBy options.Kind directory project
                    reached.Add(project, duration, ids)

                    // Code without tests, or tests of something else.
                    if not (mutants |> List.exists (fun m -> m.Status = Pending && ids.Contains m.Id)) then
                        warn $"the tests of {Path.GetFileName project.Path} reach none of the mutants"
            finally
                if not (Workspace.remove directory) then
                    warn $"a directory could not be removed: {directory}"

            let work =
                [
                    for mutant in mutants ->
                        async {
                            let reaching =
                                [
                                    for project, duration, ids in reached do
                                        if ids.Contains mutant.Id then
                                            project, duration
                                ]

                            match mutant.Status, reaching with
                            | Pending, [] -> return { mutant with Status = NoCoverage }
                            | Pending, _ ->
                                let! status = statusOf reaching mutant
                                return { mutant with Status = status }
                            | _ -> return mutant
                        }
                ]

            let! results = Async.Parallel(work, options.Concurrency)
            return Ok(List.ofArray results)
        }

    async {
        if mutants |> List.exists (fun m -> m.Status = Pending) then
            try
                return! runAll ()
            with CannotRun reason ->
                return Error reason
        else
            return Ok mutants
    }
