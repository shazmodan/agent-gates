/// Writes a first `gate.json`.
module AgentGates.Gate.Init

open System
open System.IO
open System.Text
open System.Text.Encodings.Web
open System.Text.Json
open AgentGates.Core
open AgentGates.Gate.Config

/// What is in a repository.
type Detected =
    {
        Solution: string
        HasFSharp: bool
        HasFSharpProject: bool
        HasCSharpProject: bool
        /// Directories with C# projects that have tests, and whether all projects in them do.
        CSharpTests: (string * bool) list
        /// F# projects that have tests.
        FSharpTests: string list
        HasTests: bool
        /// A test project collects coverage.
        HasCoverage: bool
        /// The main branch, when it is not `main`.
        Since: string option
    }

let private hasExtension (extensions: string list) (path: string) =
    extensions
    |> List.exists (fun e -> path.EndsWith(e, StringComparison.OrdinalIgnoreCase))

/// The solution nearest to the top of the repository, or the project when there is no solution.
let chooseSolution (files: string list) : Result<string, string> =
    let nearest extensions =
        files
        |> List.filter (hasExtension extensions)
        |> List.groupBy (fun path -> path |> Seq.filter ((=) '/') |> Seq.length)
        |> List.sortBy fst
        |> List.tryHead
        |> Option.map (snd >> List.sort)

    match nearest [ ".sln"; ".slnx" ] |> Option.orElse (nearest [ ".csproj"; ".fsproj" ]) with
    | None -> Error "there is no solution or project for C# or F# in the repository"
    | Some [ one ] -> Ok one
    | Some several ->
        let names = several |> List.truncate 10 |> String.concat ", "
        Error $"there is more than one to choose from ({names}); choose with --solution <path>"

/// Whether this tool reads the content of such a file. The names of lock files end with the last one.
let private isRead =
    hasExtension
        [
            ".sln"
            ".slnx"
            ".csproj"
            ".fsproj"
            ".props"
            ".targets"
            "packages.lock.json"
        ]

/// The files that git does not ignore, wherever links lead.
let private listFiles (repo: Git.Repo) : Async<Result<string list, string>> =
    async {
        let! tracked = Git.listFiles repo None
        let! untracked = Git.untrackedFiles repo

        return
            match tracked, untracked with
            | Error e, _
            | _, Error e -> Error(Git.describe e)
            | Ok tracked, Ok untracked ->
                // git still lists a file that was deleted.
                tracked @ (untracked |> List.map _.Value)
                |> List.filter (fun path -> File.Exists(Path.Combine(Git.repoRoot repo, path)))
                |> Ok
    }

/// The files that git does not ignore, without those to read that a link takes out of the repository.
let filesOf (repo: Git.Repo) : Async<Result<string list, string>> =
    async {
        let! files = listFiles repo

        return
            files
            |> Result.map (
                List.filter (fun path ->
                    not (isRead path) || Result.isOk (AnalyzerSetup.inside (Git.repoRoot repo) path))
            )
    }

/// Looks at the files that git does not ignore.
let detect (repo: Git.Repo) (chosen: string option) : Async<Result<Detected, string>> =
    async {
        let! files = filesOf repo

        let! tests =
            Git.filesContainingWithUntracked repo [ "Microsoft.NET.Test.Sdk"; "<IsTestProject>true" ]

        let! coverage = Git.filesContainingWithUntracked repo [ "coverlet.collector" ]
        let! main = Git.resolveCommit repo "main"
        let! master = Git.resolveCommit repo "master"

        match files, tests, coverage with
        | Error reason, _, _ -> return Error reason
        | _, Error e, _
        | _, _, Error e -> return Error(Git.describe e)
        | Ok files, Ok tests, Ok coverage ->
            // git also searches behind a link to a directory. What it finds outside of the repository is not used.
            let known = Collections.Generic.HashSet<string> files
            let tests = tests |> List.filter known.Contains
            let coverage = coverage |> List.filter known.Contains

            // `Directory.Packages.props` names a package without using it.
            let isUsed =
                List.exists (fun (path: string) ->
                    hasExtension [ ".csproj"; ".fsproj"; ".props"; ".targets" ] path
                    && not (path.EndsWith("Directory.Packages.props", StringComparison.OrdinalIgnoreCase)))

            let solution =
                match chosen with
                | None -> chooseSolution files
                | Some path ->
                    match Paths.repoPath path with
                    | Error e -> Error(Paths.describe e)
                    | Ok path when List.contains path.Value files -> Ok path.Value
                    | Ok path ->
                        AnalyzerSetup.whyOutside (Git.repoRoot repo) path.Value
                        |> Option.defaultValue $"{path.Value} is not a file in the repository"
                        |> Error

            return
                solution
                |> Result.map (fun solution ->
                    {
                        Solution = solution
                        HasFSharp = files |> List.exists (hasExtension [ ".fs"; ".fsi"; ".fsx" ])
                        HasFSharpProject = files |> List.exists (hasExtension [ ".fsproj" ])
                        HasCSharpProject = files |> List.exists (hasExtension [ ".csproj" ])
                        CSharpTests =
                            tests
                            |> List.filter (hasExtension [ ".csproj" ])
                            |> List.map (fun path -> (Path.GetDirectoryName path).Replace('\\', '/'))
                            |> List.distinct
                            |> List.sort
                            |> List.map (fun directory ->
                                let isInside (path: string) =
                                    directory = ""
                                    || path.StartsWith(directory + "/", StringComparison.OrdinalIgnoreCase)

                                let others =
                                    files
                                    |> List.filter (fun path -> hasExtension [ ".csproj" ] path && isInside path)
                                    |> List.except tests

                                // One at the top would leave out everything.
                                directory, directory <> "" && others.IsEmpty)
                        FSharpTests =
                            files
                            |> List.filter (fun path ->
                                hasExtension [ ".fsproj" ] path
                                && AnalyzerSetup.inside (Git.repoRoot repo) path
                                   |> Result.bind SarifInput.readOrdinary
                                   |> Result.exists FSharpAnalyzersStep.isTestProject)
                            |> List.distinct
                            |> List.sort
                        HasTests = isUsed tests
                        HasCoverage = isUsed tests && isUsed coverage
                        Since =
                            match main, master with
                            | Error _, Ok _ -> Some "master"
                            | _ -> None
                    })
    }

/// Whether a glob made of a path, perhaps with `/**` after it, only matches that path. A name can have a `*` in it on
/// Linux, which would match other names too.
let private isWritable (glob: string) =
    let path =
        if glob.EndsWith("/**", StringComparison.Ordinal) then
            glob.Substring(0, glob.Length - 3)
        else
            glob

    not (path.Contains '*') && Result.isOk (Globs.validate glob)

/// The text of `gate.json`, with the steps that can run. `analyzers` is the directory of those for F#.
let write
    (detected: Detected)
    (hasChangeGuard: bool)
    (hasFormat: bool)
    (analyzers: string option)
    (hasSightlines: bool)
    : string =
    use stream = new MemoryStream()

    (use writer =
        new Utf8JsonWriter(
            stream,
            JsonWriterOptions(Indented = true, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping)
        )

     let list (name: string) (values: string list) =
         writer.WriteStartArray name
         values |> List.iter writer.WriteStringValue
         writer.WriteEndArray()

     let stepWith (id: string) modes dependsOn more =
         writer.WriteStartObject()
         writer.WriteString("id", id)
         writer.WriteString("builtin", id)
         more ()
         list "modes" modes

         if not (List.isEmpty dependsOn) then
             list "dependsOn" dependsOn

         writer.WriteEndObject()

     let step id modes dependsOn = stepWith id modes dependsOn ignore

     let exclude (globs: string list) =
         match globs |> List.filter isWritable with
         | [] -> ()
         | globs -> list "exclude" globs

     let always, whenDone = [ "fast"; "full" ], [ "full" ]
     writer.WriteStartObject()

     writer.WriteString(
         "$schema",
         "https://raw.githubusercontent.com/shazmodan/agent-gates/main/schemas/gate.schema.json"
     )

     writer.WriteString("solution", detected.Solution)
     detected.Since |> Option.iter (fun since -> writer.WriteString("since", since))
     writer.WriteStartArray "steps"
     step "build" always []

     if hasFormat then
         step "format" always []

     if hasChangeGuard then
         step "change-guard" always []

     if detected.HasCSharpProject then
         let excluded =
             detected.CSharpTests
             |> List.filter snd
             |> List.map (fun (directory, _) -> $"{directory}/**")

         stepWith "csharp-complexity" always [] (fun () -> exclude excluded)

     if detected.HasTests then
         step "test" whenDone [ "build" ]

     if detected.HasCoverage then
         step "diff-coverage" whenDone [ "test" ]

     analyzers
     |> Option.iter (fun path ->
         stepWith "fsharp-analyzers" whenDone [ "build" ] (fun () ->
             list "analyzers" [ path ]
             exclude detected.FSharpTests))

     if hasSightlines then
         step "sightlines-diff" whenDone [ "build" ]

     step "nuget-audit" whenDone [ "build" ]
     writer.WriteEndArray()
     writer.WriteEndObject())

    Encoding.UTF8.GetString(stream.ToArray()).ReplaceLineEndings "\n" + "\n"

/// Adds the directory of the gate to `.gitignore`, unless it is there. Gives whether it did.
let private ignoreOutput (root: string) : Result<bool, string> =
    let file = FileInfo(Path.Combine(root, ".gitignore"))

    if not (isNull file.LinkTarget) then
        Error ".gitignore is a symbolic link"
    elif file.Exists && file.Length > 1_000_000L then
        Error ".gitignore is too large"
    else
        let text =
            if file.Exists && file.Length > 0L then
                File.ReadAllText file.FullName
            else
                ""

        let isThere =
            Text.splitLines text
            |> List.exists (fun line -> line.Trim().Trim('/') = OutputDirectory.name)

        if isThere then
            Ok false
        else
            let newLine = if text.Contains "\r\n" then "\r\n" else "\n"
            let start = if text = "" || text.EndsWith '\n' then "" else newLine
            File.AppendAllText(file.FullName, $"{start}{OutputDirectory.name}/{newLine}")
            Ok true

let private writeConfig (root: string) (force: bool) (text: string) : Result<unit, string> =
    let file = FileInfo(Path.Combine(root, defaultName))

    if not (isNull file.LinkTarget) then
        Error $"{defaultName} is a symbolic link"
    elif file.Exists && not force then
        Error $"there is a {defaultName} already; --force replaces it"
    else
        // Without force, also not one that somebody else just made.
        use stream =
            new FileStream(file.FullName, (if force then FileMode.Create else FileMode.CreateNew), FileAccess.Write)

        stream.Write(Encoding.UTF8.GetBytes text)
        Ok()

/// Before anything else is done.
let private refuseExisting (root: string) (force: bool) : Result<unit, string> =
    if not force && File.Exists(Path.Combine(root, defaultName)) then
        Error $"there is a {defaultName} already; --force replaces it"
    else
        Ok()

/// Writes the files, and tells what to do next. `find` looks for a tool, and `findAnalyzers` for the directory of
/// analyzers for F#.
let runWith
    (findAnalyzers: string -> Async<string option>)
    (find: Tools.Tool -> Async<Tools.State>)
    (repo: Git.Repo)
    (solution: string option)
    (force: bool)
    : Async<Result<string list, string>> =
    async {
        let root = Git.repoRoot repo

        // Before looking for tools, which takes a moment.
        match refuseExisting root force with
        | Error reason -> return Error reason
        | Ok() ->
            match! detect repo solution with
            | Error reason -> return Error reason
            | Ok detected ->
                let! changeGuard = find Tools.changeGuard

                let! fantomas =
                    if detected.HasFSharp then
                        find Tools.fantomas
                    else
                        async.Return Tools.Available

                let! analyzers =
                    if detected.HasFSharpProject then
                        async {
                            match! find Tools.fsharpAnalyzers with
                            | Tools.Available ->
                                let! path = findAnalyzers root
                                return Tools.Available, path
                            | state -> return state, None
                        }
                    else
                        async.Return(Tools.Available, None)

                let usesSightlines = hasExtension [ ".sln"; ".slnx" ] detected.Solution

                let! sightlines =
                    if usesSightlines then
                        find Tools.sightlines
                    else
                        async.Return Tools.Available

                let text =
                    write
                        detected
                        (changeGuard = Tools.Available)
                        (fantomas = Tools.Available)
                        (snd analyzers)
                        (usesSightlines && sightlines = Tools.Available)

                // A path can have something that the configuration does not allow.
                match parse text with
                | Error reason -> return Error reason
                | Ok config ->
                    let written =
                        try
                            writeConfig root force text |> Result.bind (fun () -> ignoreOutput root)
                        with
                        | :? IOException
                        | :? UnauthorizedAccessException as ex -> Error ex.Message

                    let missing step state =
                        match state with
                        | Tools.Available -> []
                        | Tools.Missing commands ->
                            [
                                $"The step '{step}' is left out, because its tool is not installed. Install it, then run `dotnet gate init --force`:"
                                yield! commands |> List.map (fun command -> $"  {command}")
                            ]
                        | Tools.Broken reason ->
                            [ $"The step '{step}' is left out, because its tool does not work: {reason}" ]

                    return
                        written
                        |> Result.map (fun addedIgnore ->
                            let steps = config.Steps |> List.map _.Id |> String.concat ", "

                            [
                                $"Wrote {defaultName} for {detected.Solution} with the steps {steps}."

                                if addedIgnore then
                                    $"Added {OutputDirectory.name}/ to .gitignore."

                                yield! missing "change-guard" changeGuard
                                yield! missing "format" fantomas
                                yield! missing "fsharp-analyzers" (fst analyzers)

                                match fst analyzers with
                                | Tools.Missing _ ->
                                    "  Or run `dotnet gate init --force --fsharp-analyzers`, which also adds the analyzers."
                                | Tools.Available
                                | Tools.Broken _ -> ()

                                yield! missing "sightlines-diff" sightlines

                                if detected.HasFSharpProject && analyzers = (Tools.Available, None) then
                                    $"The step 'fsharp-analyzers' is left out, because there are no analyzers. Add {FSharpAnalyzersStep.package} to a project with PrivateAssets=\"all\", run `dotnet restore`, then `dotnet gate init --force`. Or run `dotnet gate init --force --fsharp-analyzers`, which does all of it."

                                for step in config.Steps do
                                    match step.Work with
                                    | Builtin(FSharpAnalyzers analyzers) when not analyzers.Exclude.IsEmpty ->
                                        let names = analyzers.Exclude |> String.concat ", "

                                        $"The step '{step.Id}' leaves out {names}, because they say that they have tests. Look at 'exclude' in {defaultName}."
                                    | Builtin _
                                    | Command _ -> ()

                                match detected.CSharpTests |> List.filter (snd >> not) with
                                | [] -> ()
                                | mixed ->
                                    let names =
                                        mixed
                                        |> List.map (fun (directory, _) -> if directory = "" then "." else directory)
                                        |> String.concat ", "

                                    $"The step 'csharp-complexity' also measures the tests in {names}, because other code can be there. Add globs for them to 'exclude' in {defaultName}."

                                if not detected.HasTests then
                                    "There is no step for tests, because no project refers to Microsoft.NET.Test.Sdk."
                                elif not detected.HasCoverage then
                                    "There is no step for the coverage of changed lines, because no test project refers to coverlet.collector."

                                let docs = "https://github.com/shazmodan/agent-gates/blob/main/docs/gate.md"

                                let mutation =
                                    [
                                        if detected.HasCSharpProject then
                                            $"'stryker' for C# ({docs}#mutation-testing-with-strykernet)"
                                        if detected.HasFSharpProject then
                                            $"'fsmutate' for F# ({docs}#mutation-testing-with-fsmutate)"
                                    ]
                                    |> String.concat " and "

                                if detected.HasTests && mutation <> "" then
                                    $"There is no step for mutation tests, because nothing says which tests belong to which project. Add {mutation} yourself."

                                $"Look at {defaultName} and commit it. The gate reports a change of it until it is on the main branch (`dotnet gate explain GATE003`)."
                            ])
    }

/// The same, and installs the analyzers for F# first. When anything fails, nothing is changed.
let runWithAnalyzers
    (host: AnalyzerSetup.Host)
    (repo: Git.Repo)
    (solution: string option)
    (force: bool)
    : Async<Result<string list, string>> =
    async {
        let root = Git.repoRoot repo

        match refuseExisting root force with
        | Error reason -> return Error reason
        | Ok() ->
            let! all = listFiles repo
            let! detected = detect repo solution
            let! files = filesOf repo

            // Said here, because leaving one out could overlook another version of the package.
            let outside =
                all
                |> Result.toOption
                |> Option.bind (List.filter isRead >> List.tryPick (AnalyzerSetup.whyOutside root))

            match outside, detected, files with
            | Some reason, _, _
            | None, Error reason, _
            | None, _, Error reason -> return Error reason
            | None, Ok detected, Ok files ->
                return!
                    AnalyzerSetup.run host root files detected.Solution (fun path installed ->
                        async {
                            let! written =
                                runWith (fun _ -> async.Return(Some path)) host.Find repo solution force

                            return written |> Result.map (fun lines -> installed @ lines)
                        })
    }

/// Writes the files, with the analyzers for F# that a project uses.
let run
    (find: Tools.Tool -> Async<Tools.State>)
    (repo: Git.Repo)
    (solution: string option)
    (force: bool)
    : Async<Result<string list, string>> =
    let findAnalyzers (root: string) =
        async {
            let! files = filesOf repo

            match files |> Result.map (AnalyzerSetup.usedVersions root) with
            | Ok(Some versions) -> return! FSharpAnalyzersStep.findPackage versions root
            | Ok None
            | Error _ -> return None
        }

    runWith findAnalyzers find repo solution force
