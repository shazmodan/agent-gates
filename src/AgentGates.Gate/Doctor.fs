/// Looks for what keeps the gate from working.
module AgentGates.Gate.Doctor

open System
open AgentGates.Core
open AgentGates.Gate.Config

type Check =
    | Good of string
    /// It works, but could be better.
    | Advice of string
    | Problem of text: string * fix: string

let private describe name (state: Tools.State) =
    match state with
    | Tools.Available -> Good $"{name} is installed"
    | Tools.Missing commands ->
        let commands =
            commands |> List.map (fun command -> $"`{command}`") |> String.concat ", then "

        Problem($"{name} is not installed", $"run {commands}")
    | Tools.Broken reason -> Problem($"{name} does not work: {reason}", "run it to see more")

/// A program that prints one line.
let private ask root executable args =
    async {
        match! Process.run (Process.spec executable args root) with
        | Error e -> return Error(Process.describe e)
        | Ok result when result.ExitCode <> 0 -> return Error $"it ended with exit code {result.ExitCode}"
        | Ok result -> return Ok(result.StdOut.Trim())
    }

/// Looks at everything that the configuration needs. `find` looks for a tool.
let run
    (find: Tools.Tool -> Async<Tools.State>)
    (cacheDirectory: Result<string, string>)
    (repo: Git.Repo)
    (config: Result<GateConfig, string>)
    : Async<Check list> =
    async {
        let root = Git.repoRoot repo
        let! git = ask root "git" [ "--version" ]
        let! sdk = ask root "dotnet" [ "--version" ]
        let! since = ChangeGuardStep.findBase repo None
        let! files = Git.listFiles repo None

        let general =
            [
                match git with
                | Ok version -> Good version
                | Error reason -> Problem($"git does not work: {reason}", "install git")

                match sdk with
                | Ok version -> Good $".NET SDK {version}"
                | Error reason ->
                    Problem(
                        $"there is no .NET SDK for this repository: {reason}",
                        "install the one that global.json asks for"
                    )

                match since with
                | Ok _ -> Good "there is a main branch to compare with"
                | Error problem -> Advice(ChangeGuardStep.describeProblem problem)

                match cacheDirectory with
                | Ok _ -> ()
                | Error reason -> Problem(reason, "set HOME or XDG_CACHE_HOME")
            ]

        match config with
        | Error reason -> return general @ [ Problem(reason, "repair it, or write one with `dotnet gate init`") ]
        | Ok config ->
            let uses builtin =
                config.Steps |> List.exists (fun step -> step.Work = Builtin builtin)

            let! guard = find Tools.changeGuard

            let hasFSharp =
                files
                |> Result.defaultValue []
                |> List.exists (fun path ->
                    [ ".fs"; ".fsi"; ".fsx" ]
                    |> List.exists (fun e -> path.EndsWith(e, StringComparison.OrdinalIgnoreCase)))

            let! fantomas =
                if uses Builtin.Format && hasFSharp then
                    async {
                        let! state = find Tools.fantomas
                        return [ describe "Fantomas" state ]
                    }
                else
                    async.Return []

            let analyzers =
                config.Steps
                |> List.choose (fun step ->
                    match step.Work with
                    | Builtin(FSharpAnalyzers analyzers) -> Some analyzers.Paths
                    | Builtin _
                    | Command _ -> None)

            let! analyzers =
                if analyzers.IsEmpty then
                    async.Return []
                else
                    async {
                        let! state = find Tools.fsharpAnalyzers

                        let! found =
                            analyzers
                            |> List.map (FSharpAnalyzersStep.findAnalyzers root)
                            |> Async.Sequential

                        return
                            describe "fsharp-analyzers" state
                            :: [
                                for result in found do
                                    match result with
                                    | Ok _ -> Good "the analyzers for F# are there"
                                    | Error reason ->
                                        Problem(reason, "add the package to a project, and run `dotnet restore`")
                            ]
                    }

            let! floorplan =
                if uses FloorplanDiff then
                    async {
                        let! state = find Tools.floorplan
                        return [ describe "Floorplan" state ]
                    }
                else
                    async.Return []

            let usesAny (isWanted: Config.Builtin -> bool) =
                config.Steps
                |> List.exists (fun step ->
                    match step.Work with
                    | Builtin builtin -> isWanted builtin
                    | Command _ -> false)

            let hasProject (extension: string) =
                files
                |> Result.defaultValue []
                |> List.exists _.EndsWith(extension, StringComparison.OrdinalIgnoreCase)

            // Steps that work for one language, so that a repository can have the other one without them.
            let missingSteps language extension (complexity, hasComplexity) (mutation, hasMutation) =
                [
                    if hasProject extension then
                        if not hasComplexity then
                            Advice $"no step has limits for the complexity of {language}: add '{complexity}'"

                        if uses Builtin.Test && not hasMutation then
                            Advice $"no step looks at how good the tests of {language} are: add '{mutation}'"
                ]

            let missingSteps =
                missingSteps
                    "C#"
                    ".csproj"
                    ("csharp-complexity", usesAny _.IsCSharpComplexity)
                    ("stryker", usesAny _.IsStryker)
                @ missingSteps
                    "F#"
                    ".fsproj"
                    ("fsharp-analyzers", usesAny _.IsFSharpAnalyzers)
                    ("fsmutate", usesAny _.IsFsmutate)

            let! fsmutate =
                if usesAny _.IsFsmutate then
                    async {
                        let! state = find Tools.fsmutate
                        return [ describe "fsmutate" state ]
                    }
                else
                    async.Return []

            let! stryker =
                if usesAny _.IsStryker then
                    async {
                        let! state = find Tools.stryker
                        return [ describe "Stryker" state ]
                    }
                else
                    async.Return []

            return
                general
                @ [
                    Good $"the configuration has {config.Steps.Length} steps"

                    match guard with
                    | Tools.Available when not (uses ChangeGuard) ->
                        Advice "change-guard is installed, but no step uses it"
                    | state -> describe "change-guard" state

                    yield! fantomas
                    yield! analyzers
                    yield! floorplan
                    yield! fsmutate
                    yield! stryker
                    yield! missingSteps

                    for step in config.Steps do
                        match step.Work with
                        | Builtin _ -> ()
                        | Command command ->
                            let path = Environment.GetEnvironmentVariable "PATH"

                            match Process.resolveExecutable path command.Executable with
                            | Some _ -> Good $"the program of step '{step.Id}' is there"
                            | None ->
                                Problem(
                                    $"the program of step '{step.Id}' is not there: {command.Executable}",
                                    "install it, or give its full path"
                                )
                ]
    }

/// The checks for a person, and whether there is no problem.
let report (checks: Check list) : string * bool =
    let lines =
        checks
        |> List.collect (fun check ->
            match check with
            | Good text -> [ $"ok       {text}" ]
            | Advice text -> [ $"advice   {text}" ]
            | Problem(text, fix) -> [ $"problem  {text}"; $"         fix: {fix}" ])
        |> List.map (Text.sanitizeForTerminal >> fun line -> line + "\n")

    let isGood =
        checks
        |> List.forall (fun check ->
            match check with
            | Problem _ -> false
            | Good _
            | Advice _ -> true)

    String.concat "" lines, isGood
