/// Builds the copy with all mutants, and leaves out those that do not compile.
module AgentGates.FsMutate.Build

open System
open System.IO
open System.Text
open System.Xml
open System.Xml.Linq
open AgentGates
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.FsMutate.Model

/// How often it is tried to build without the mutants that caused errors.
let maxAttempts = 10

/// Up to which attempt mutants get another chance. The others are enough to leave them out again.
let private lastChance = 5

let private timeout = TimeSpan.FromMinutes 30.0

let private describe (error: BuildLog.Diagnostic) =
    let place =
        if error.File = "" then
            ""
        else
            $"{Path.GetFileName error.File}:{error.Line}:{error.Column}: "

    $"{place}{error.Code}: {error.Message}"

/// Builds a project and what it needs. Gives the errors, of which there are none when it was built.
let private build (project: string) : Async<Result<BuildLog.Diagnostic list, string>> =
    async {
        let directory = Path.GetDirectoryName project
        // The reader looks for this name in the log.
        let log = $"{Guid.NewGuid():N}.binlog"

        try
            let! result =
                Projects.dotnet
                    directory
                    timeout
                    [
                        "build"
                        Path.GetFileName project
                        "-nologo"
                        "-nodeReuse:false"
                        "-p:UseSharedCompilation=false"
                        // Mutants can cause warnings, such as for code that is never reached.
                        "-p:TreatWarningsAsErrors=false"
                        "-p:MSBuildTreatWarningsAsErrors=false"
                        "-p:WarningsAsErrors="
                        $"-bl:{log};ProjectImports=None"
                    ]

            match result with
            | Error e -> return Error(Process.describe e)
            | Ok result when result.ExitCode = 0 -> return Ok []
            | Ok result ->
                return
                    BuildLog.read (Path.Combine(directory, log))
                    |> Result.map (List.filter (fun d -> d.Severity = Severity.Error))
                    |> Result.bind (fun errors ->
                        if errors.IsEmpty then
                            Error $"the build of {Path.GetFileName project} failed with exit code {result.ExitCode}"
                        else
                            Ok errors)
        finally
            File.Delete(Path.Combine(directory, log))
    }

/// Builds projects one after another, up to the first that has errors.
let rec private buildAll (projects: string list) =
    async {
        match projects with
        | [] -> return Ok []
        | project :: others ->
            match! build project with
            | Ok [] -> return! buildAll others
            | outcome -> return outcome
    }

/// Writes a file of the copy. Code of the repository, which ran in the first build, can have made a link of it or of a
/// directory above it; one that leads out of the copy is refused, so that nothing outside of the copy is written.
let private write (copy: string) (path: string) (save: Stream -> unit) : Result<unit, string> =
    let full = Path.GetFullPath path

    match Paths.toRepoPath copy full |> Result.bind (Paths.resolveWithin copy) with
    | Ok full ->
        use stream = new FileStream(full, FileMode.Create)
        save stream
        Ok()
    | Error _ -> Error $"{Path.GetFileName path} in the copy became a link that leads out of it"

let private writeText copy path (text: string) =
    write copy path (fun stream -> stream.Write(ReadOnlySpan(UTF8Encoding(false).GetBytes text)))

/// Adds the module with the switches to a project, before all of its files.
let private addControl (copy: string) (project: string) : Result<unit, string> =
    try
        let control = Path.Combine(Path.GetDirectoryName project, Schemata.controlFile)

        if File.Exists control then
            Error $"the project already has a file {Schemata.controlFile}"
        else
            use reader =
                XmlReader.Create(project, XmlReaderSettings(DtdProcessing = DtdProcessing.Prohibit))

            let document = XDocument.Load(reader, LoadOptions.PreserveWhitespace)
            reader.Close()
            let name local = document.Root.Name.Namespace + local

            document.Root.Add(
                XElement(name "ItemGroup", XElement(name "CompileBefore", XAttribute("Include", Schemata.controlFile)))
            )

            writeText copy control Schemata.control
            |> Result.bind (fun () ->
                write copy project (fun stream -> document.Save(stream, SaveOptions.DisableFormatting)))
    with
    | :? XmlException
    | :? IOException
    | :? UnauthorizedAccessException as e -> Error $"cannot change {Path.GetFileName project}: {e.Message}"

/// `run` with a way to build projects, which gives the errors.
let runWith
    (buildAll: string list -> Async<Result<BuildLog.Diagnostic list, string>>)
    (copy: string)
    (project: string)
    (tests: string list)
    (sources: (string * string) list)
    (mutants: Mutant list)
    : Async<Result<Mutant list, string>> =
    let full path =
        Path.GetFullPath(Path.Combine(copy, path))

    let files =
        let texts = Map.ofList sources

        mutants
        |> List.filter (fun m -> m.Status = Pending)
        |> List.map _.File
        |> List.distinct
        |> List.map (fun file -> file, texts[file])

    /// The path that the compiler gives, or one that starts at the project.
    let pathOf (error: BuildLog.Diagnostic) =
        if error.File = "" then
            ""
        else
            let directory =
                if error.Project = "" then
                    copy
                else
                    Path.GetDirectoryName(full error.Project)

            Path.GetFullPath(Path.Combine(directory, error.File))

    let withStatus status (ids: Set<int>) =
        List.map (fun (m: Mutant) -> if ids.Contains m.Id then { m with Status = status } else m)

    /// `doubtful` are those that were left out and could compile now, without the ones around them.
    let rec attempt number (doubtful: Set<int>) (mutants: Mutant list) =
        async {
            let written =
                [
                    for file, text in files do
                        let text, placed =
                            Schemata.rewrite text (mutants |> List.filter (fun m -> m.File = file))

                        full file, placed, writeText copy (full file) text
                ]

            let placed = written |> List.map (fun (file, placed, _) -> file, placed)

            let refused =
                written
                |> List.tryPick (fun (_, _, outcome) ->
                    match outcome with
                    | Error reason -> Some reason
                    | Ok() -> None)

            match!
                refused
                |> Option.map (Error >> async.Return)
                |> Option.defaultWith (fun () -> buildAll tests)
            with
            | Error reason -> return Error reason
            | Ok [] when doubtful.IsEmpty || number > lastChance -> return Ok mutants
            | Ok [] -> return! mutants |> withStatus Pending doubtful |> attempt (number + 1) Set.empty
            | Ok errors ->
                let guilty =
                    [
                        for file, placed in placed do
                            match errors |> List.filter (fun e -> pathOf e = file) with
                            | [] -> ()
                            // The columns of the log start at 1.
                            | errors -> Schemata.blame placed (errors |> List.map (fun e -> e.Line, e.Column - 1))
                    ]
                    |> Set.unionMany

                if guilty.IsEmpty || number = maxAttempts then
                    return Error $"the project does not build with the mutants: {describe errors.Head}"
                else
                    let again =
                        placed
                        |> List.map (fun (_, placed) -> Schemata.doubtful placed guilty)
                        |> Set.unionMany

                    return!
                        mutants
                        |> withStatus CompileError guilty
                        |> attempt (number + 1) (doubtful + again)
        }

    async {
        match! buildAll tests with
        | Error reason -> return Error reason
        | Ok(error :: _) -> return Error $"the project does not build without mutants: {describe error}"
        | Ok [] ->
            match addControl copy project with
            | Error reason -> return Error reason
            | Ok() -> return! attempt 1 Set.empty mutants
    }

/// Builds the test projects in the copy, first as they are and then with the mutants in `project`. Gives the mutants,
/// with `CompileError` for those that had to be left out. `sources` are the paths and texts of the files that have them.
let run copy project tests sources mutants =
    runWith buildAll copy project tests sources mutants
