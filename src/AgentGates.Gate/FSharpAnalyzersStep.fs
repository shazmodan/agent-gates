/// Runs analyzers of FSharp.Analyzers.SDK on the F# projects of the solution (ADR-023).
module AgentGates.Gate.FSharpAnalyzersStep

open System
open System.IO
open System.Security.Cryptography
open System.Text.Json
open System.Text.RegularExpressions
open System.Xml
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Core.Process
open AgentGates.Gate.Config
open AgentGates.Gate.Step

/// Largest output that is kept, in bytes.
let private maxOutput = 20 * 1024 * 1024

let private resultFile = "analyzers.sarif"

let private graphFile = "projects.json"

/// The program and first arguments of the installed tool.
let installed: string * string list = "dotnet", [ Tools.fsharpAnalyzers.Command ]

/// The analyzers that `gate init` looks for.
let package = "FSharp.CognitiveComplexity.Analyzers"

/// The messages with a measured value: the name of the function, then the value. They are a contract with the
/// analyzers (plan 02 §8).
let private measured =
    [
        "FCC001", @"^Cognitive complexity of '(.+)' is ([0-9]+) \(limit [0-9]+\)"
        "FCC002", "^Match nesting depth in '(.+)' is ([0-9]+)"
        "FCC003", "^'(.+)' has ([0-9]+) parameters"
        "FCC004", "^'(.+)' is ([0-9]+) lines long"
    ]
    |> List.map (fun (rule, pattern) ->
        rule, Regex(pattern, RegexOptions.CultureInvariant ||| RegexOptions.NonBacktracking))

/// Adds the measured value to a finding that has one, so that a worse one is seen. The name of the function is what
/// makes it the same finding: the rest of the message changes with the value.
let withMetric (finding: Finding) : Finding =
    measured
    |> List.tryFind (fun (rule, _) -> rule = finding.RuleId)
    |> Option.map (fun (_, pattern) -> pattern.Match finding.Message)
    |> Option.filter _.Success
    |> Option.map (fun found ->
        let name = found.Groups[1].Value

        // The name of a value without one has its line in it.
        let subject =
            if name.StartsWith("<anonymous", StringComparison.Ordinal) then
                "<anonymous>"
            else
                name

        { finding with
            Fingerprint = ""
            Properties =
                finding.Properties
                |> Map.add "metric.value" found.Groups[2].Value
                |> Map.add "metric.direction" "higher-is-worse"
                |> Map.add SarifInput.subjectProperty subject
        })
    |> Option.defaultValue finding

/// Whether a finding should have a measured value, but its message is not one of the known ones. A worse value would
/// not be seen then. The analyzers say it in another way when a function is nested too deeply for a value.
let private isNotUnderstood (finding: Finding) =
    measured |> List.exists (fun (rule, _) -> rule = finding.RuleId)
    && not (finding.Properties.ContainsKey "metric.value")
    && not (finding.Message.StartsWith("Incomplete cognitive complexity: ", StringComparison.Ordinal))

/// What the tool logs as its own error, such as an analyzer that crashed, or a result that it could not write. It can
/// end with 0 then, and leave a result that says that everything went well.
let private ownError (result: ProcessResult) : string option =
    Text.splitLines result.StdOut @ Text.splitLines result.StdErr
    |> List.tryFind _.Contains("[FSharp.Analyzers.Cli] error:", StringComparison.Ordinal)

/// Whether the tool says that it looked at everything. It says no when a project does not compile, for which it ends
/// with 0, and when an analyzer crashed, which an error of another analyzer hides in the exit code.
let isComplete (sarif: string) : bool =
    try
        use document = JsonDocument.Parse sarif

        let invocations =
            [
                for run in document.RootElement.GetProperty("runs").EnumerateArray() do
                    match run.TryGetProperty "invocations" with
                    | true, invocations -> yield! invocations.EnumerateArray()
                    | false, _ -> ()
            ]

        not invocations.IsEmpty
        && invocations
           |> List.forall (fun invocation ->
               match invocation.TryGetProperty "executionSuccessful" with
               | true, value -> value.ValueKind = JsonValueKind.True
               | _ -> false)
    with
    | :? JsonException
    | :? InvalidOperationException
    | :? Collections.Generic.KeyNotFoundException -> false

/// Whether the text of a project says that it has tests. Only for `gate init`, which a person runs: a change can say it
/// of any project. One that cannot be read has none.
let isTestProject (text: string) : bool =
    let mutable found = false

    let visit (reader: XmlReader) =
        match reader.LocalName with
        | "PackageReference" ->
            if "Microsoft.NET.Test.Sdk".Equals(reader.GetAttribute "Include", StringComparison.OrdinalIgnoreCase) then
                found <- true

            false
        | "IsTestProject" ->
            if reader.ReadElementContentAsString().Trim().Equals("true", StringComparison.OrdinalIgnoreCase) then
                found <- true

            true
        | _ -> false

    match XmlInput.read text visit with
    | Ok() -> found
    | Error _ -> false

let private hasExtension (extension: string) (path: string) =
    path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)

/// Runs a program of .NET at the top of the repository, without build servers that stay.
let runDotnet root (timeout: TimeSpan) (executable: string) (args: string list) =
    let spec = Process.spec executable args root

    Process.run
        { spec with
            Timeout = timeout
            MaxOutputBytes = maxOutput
            Environment =
                { spec.Environment with
                    Set = ("MSBUILDDISABLENODEREUSE", "1") :: spec.Environment.Set
                }
        }

/// Whether the names in a solution can be read from `dotnet sln list`, which prints one on each line: a line break in a
/// name would make another name of its end. Only XML can write one, also as a default value in a document type.
let private checkNames (solution: string) : Result<unit, string> =
    if not (File.Exists solution) then
        Error "it does not exist"
    elif hasExtension ".slnx" solution then
        let mutable found = false

        let visit (reader: XmlReader) =
            match reader.GetAttribute "Path" with
            | null -> ()
            | path -> found <- found || Seq.exists Char.IsControl path

            false

        SarifInput.readOrdinary solution
        |> Result.bind (fun text ->
            if text.Contains("<!DOCTYPE", StringComparison.Ordinal) then
                Error "it has a document type"
            else
                XmlInput.read text visit)
        |> Result.bind (fun () ->
            if found then
                Error "it has a path with a control character"
            else
                Ok())
    else
        Ok()

/// Whether a path ends as those of projects do. On Windows, `A.fsproj.` and `A.fsproj::$DATA` are `A.fsproj` too, and
/// so is a short name such as `ABCDEF~1.FSP`.
let private endsAsProject (path: string) =
    Regex.IsMatch(path, @"\.[a-z]*proj\z", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)

let private refuseName (path: string) =
    Error $"'{Text.shorten 300 path}' does not end with the extension of a project"

/// The F# projects of the solution, as full paths. Without a solution, what `dotnet build` would find.
let findProjects (root: string) (solution: string option) : Async<Result<string list, string>> =
    let listNames (args: string list) (directory: string) =
        async {
            match! runDotnet root (TimeSpan.FromMinutes 2.0) "dotnet" ([ "sln" ] @ args @ [ "list" ]) with
            | Error e -> return Error(Process.describe e)
            | Ok result when result.ExitCode <> 0 ->
                return Error $"dotnet sln list ended with exit code {result.ExitCode}"
            | Ok result ->
                let lines = Text.splitLines result.StdOut

                // A space at the start or the end of a name makes it another one, but not on every system.
                let names =
                    lines |> List.filter (fun name -> hasExtension ".fsproj" (name.TrimEnd()))

                let isHidden (line: string) =
                    let name = line.Substring(line.LastIndexOfAny [| '/'; '\\' |] + 1).TrimEnd()

                    name.Contains(".fsproj", StringComparison.OrdinalIgnoreCase)
                    && not (endsAsProject name)

                return
                    match names |> List.tryFind (fun name -> name.Trim() <> name), lines |> List.tryFind isHidden with
                    | Some name, _ -> Error $"the solution has a path with a space at its start or end: '{name}'"
                    | None, Some name -> refuseName name
                    | None, None ->
                        names
                        |> List.map (fun path -> Path.GetFullPath(Path.Combine(directory, path.Replace('\\', '/'))))
                        |> Ok
        }

    let list args directory (files: string list) =
        let problem =
            files
            |> List.tryPick (fun file ->
                match checkNames file with
                | Ok() -> None
                | Error reason -> Some $"{Path.GetFileName file} cannot be used: {reason}")

        match problem with
        | Some reason -> async.Return(Error reason)
        | None -> listNames args directory

    match solution with
    | Some path when hasExtension ".fsproj" path -> async.Return(Ok [ Path.Combine(root, path) ])
    | Some path when hasExtension ".csproj" path -> async.Return(Ok [])
    | Some path when hasExtension ".slnf" path ->
        async.Return(Error "this step cannot read a solution filter; use a solution or a project")
    // A name can start with '@', which `dotnet` would take for a file with arguments.
    | Some path ->
        let file = Path.Combine(root, path)
        list [ $"./{path}" ] (Path.GetDirectoryName file) [ file ]
    | None ->
        let files = Directory.GetFiles root |> List.ofArray

        match files |> List.filter (fun f -> hasExtension ".sln" f || hasExtension ".slnx" f) with
        | _ :: _ as solutions -> list [] root solutions
        | [] -> async.Return(Ok(files |> List.filter (hasExtension ".fsproj")))

/// The projects in what NuGet writes about a solution, as full paths.
let private readGraph (text: string) : Result<string list, string> =
    try
        use document = JsonDocument.Parse text

        Ok
            [
                for project in document.RootElement.GetProperty("projects").EnumerateObject() -> project.Name
            ]
    with
    | :? JsonException
    | :? InvalidOperationException
    | :? Collections.Generic.KeyNotFoundException -> Error "the list of projects cannot be read"

/// The F# projects in the repository that a build of the solution builds: also those that only another project refers
/// to, which the solution need not name (ADR-042). NuGet follows the same references for a restore. The directory of
/// the step has to be there.
let private findBuilt (root: string) (solution: string option) (id: string) : Async<Result<string list, string>> =
    async {
        let output = Path.Combine(root, ".gate", "run", id, graphFile)

        // They separate properties, and `%` starts a character that is written as a number.
        let escaped = output.Replace("%", "%25").Replace(";", "%3B").Replace(",", "%2C")

        let args =
            [
                "msbuild"
                yield! solution |> Option.map (fun path -> $"./{path}") |> Option.toList
                "-nologo"
                "-target:GenerateRestoreGraphFile"
                $"-property:RestoreGraphOutputPath={escaped}"
            ]

        let unknown reason =
            Error $"MSBuild does not say which projects it builds: {reason}"

        match! runDotnet root (TimeSpan.FromMinutes 5.0) "dotnet" args with
        | Error e -> return unknown (Process.describe e)
        | Ok result when result.ExitCode <> 0 ->
            let reason =
                Text.splitLines result.StdOut @ Text.splitLines result.StdErr
                |> List.tryFind _.Contains("error", StringComparison.OrdinalIgnoreCase)
                |> Option.map (fun line -> Text.shorten 300 (line.Trim()))
                |> Option.defaultValue $"exit code {result.ExitCode}"

            return unknown reason
        // It ends with 0 then, and writes nothing.
        | Ok _ when not (File.Exists output) ->
            return
                unknown
                    "it finds none; a solution file without configurations (`GlobalSection(ProjectConfigurationPlatforms)`) builds nothing"
        | Ok _ ->
            return
                match SarifInput.readText root id graphFile |> Result.bind readGraph with
                | Error reason -> unknown reason
                | Ok paths ->
                    match paths |> List.tryFind (endsAsProject >> not) with
                    | Some path -> refuseName path
                    | None ->
                        paths
                        |> List.filter (hasExtension ".fsproj")
                        |> List.map Path.GetFullPath
                        // The findings of others have no place in the repository.
                        |> List.filter (fun path ->
                            let relative = Path.GetRelativePath(root, path)

                            not (Path.IsPathRooted relative) && relative.Split([| '/'; '\\' |]).[0] <> "..")
                        |> Ok
    }

/// The F# projects that the solution names, and those that are built with them.
let private findAll (root: string) (solution: string option) (id: string) : Async<Result<string list, string>> =
    async {
        match! findProjects root solution with
        | Error reason -> return Error reason
        | Ok named ->
            let! built = findBuilt root solution id

            // Windows does not tell names apart by case.
            let key (path: string) =
                if OperatingSystem.IsWindows() then
                    path.ToUpperInvariant()
                else
                    path

            return built |> Result.map (fun built -> named @ built |> List.distinctBy key)
    }

/// The directory where NuGet keeps the packages of the user.
let private globalPackages (root: string) : Async<Result<string, string>> =
    async {
        match!
            runDotnet root (TimeSpan.FromMinutes 1.0) "dotnet" [ "nuget"; "locals"; "global-packages"; "--list" ]
        with
        | Error e -> return Error(Process.describe e)
        | Ok result ->
            let start = "global-packages: "

            return
                Text.splitLines result.StdOut
                |> List.tryFind _.StartsWith(start, StringComparison.Ordinal)
                |> Option.map (fun line -> line.Substring(start.Length).Trim())
                |> Option.filter Path.IsPathFullyQualified
                |> Option.map Ok
                |> Option.defaultValue (Error "dotnet does not say where NuGet keeps its packages")
    }

/// Where the analyzers are, or why they cannot be used. `top` is the working tree of the change, also for the base:
/// both are judged by the same analyzers.
let findAnalyzers (top: string) (paths: string list) : Async<Result<string list, string>> =
    async {
        let! packages =
            if paths |> List.exists _.StartsWith(nugetPlaceholder, StringComparison.Ordinal) then
                globalPackages top
            else
                async.Return(Ok "")

        return
            packages
            |> Result.bind (fun packages ->
                let directories =
                    paths
                    |> List.map (fun path ->
                        if path.StartsWith(nugetPlaceholder, StringComparison.Ordinal) then
                            path, Path.Combine(packages, path.Substring(nugetPlaceholder.Length + 1))
                        else
                            path, Path.Combine(top, path))

                let hasAnalyzers directory =
                    Directory.Exists directory
                    && not (Seq.isEmpty (Directory.EnumerateFiles(directory, "*.dll", SearchOption.AllDirectories)))

                match directories |> List.filter (snd >> hasAnalyzers >> not) with
                | [] when paths.IsEmpty ->
                    Error
                        $"GATE002: gate.json names no analyzers; set 'analyzers' of the step, for example to those of {package}"
                | [] -> Ok(directories |> List.map snd)
                | missing ->
                    let missing = missing |> List.map fst |> String.concat ", "

                    Error
                        $"GATE002: there are no analyzers in {missing}; a project gets them with a PackageReference and `dotnet restore`")
    }

/// What tells analyzers apart: the content of their files.
let describeAnalyzers (top: string) (paths: string list) : Async<string> =
    async {
        match! findAnalyzers top paths with
        | Error reason -> return reason
        | Ok directories ->
            return
                directories
                |> List.collect (fun directory ->
                    Directory.GetFiles(directory, "*.dll", SearchOption.AllDirectories)
                    |> List.ofArray
                    |> List.sort
                    |> List.map (fun file ->
                        use stream = File.OpenRead file
                        $"{Path.GetRelativePath(directory, file)}|{Convert.ToHexString(SHA256.HashData stream)}"))
                |> String.concat "\n"
    }

/// Numbers in a version are compared as numbers, and a version comes after its previews.
let private versionKey (version: string) =
    let parts = version.Split('-', 2)

    let key (text: string) =
        text.Split '.'
        |> List.ofArray
        |> List.map (fun part ->
            match Int32.TryParse part with
            | true, number -> 0, number, ""
            | _ -> 1, 0, part)

    key parts[0], parts.Length = 1, (if parts.Length = 1 then [] else key parts[1])

/// The newest version of the package in a directory of packages, as it is written in `gate.json`.
let newestIn (packages: string) : string option =
    let name = package.ToLowerInvariant()
    let directory = Path.Combine(packages, name)

    if Directory.Exists directory then
        Directory.GetDirectories directory
        |> List.ofArray
        |> List.filter (fun version -> Directory.Exists(Path.Combine(version, "analyzers/dotnet/fs")))
        |> List.map Path.GetFileName
        |> List.sortByDescending versionKey
        |> List.tryHead
        |> Option.map (fun version -> $"{nugetPlaceholder}/{name}/{version}/analyzers/dotnet/fs")
    else
        None

/// The version of the package that a project uses, in a directory of packages. Without one version in the project
/// files, such as for a range, the newest that is there.
let usedIn (packages: string) (versions: string list) : string option =
    match versions |> List.distinct with
    | [ version ] when
        version
        |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '.' || c = '-')
        ->
        let path =
            $"{nugetPlaceholder}/{package.ToLowerInvariant()}/{version.ToLowerInvariant()}/analyzers/dotnet/fs"

        Some path
        |> Option.filter (fun path -> Directory.Exists(path.Replace(nugetPlaceholder, packages)))
    | _ -> newestIn packages

/// The analyzers that are there to use, for `gate init`. `versions` are those that the project files name.
let findPackage (versions: string list) (root: string) : Async<string option> =
    async {
        let! packages = globalPackages root

        return
            packages
            |> Result.toOption
            |> Option.bind (fun packages -> usedIn packages versions)
    }

let private readResult (root: string) (step: Step) (result: ProcessResult) : Result<SarifInput.SarifResult, string> =
    SarifInput.readText root step.Id resultFile
    |> Result.mapError (fun reason -> $"fsharp-analyzers gave no result: {reason}")
    |> Result.bind (fun text ->
        if isComplete text then
            SarifInput.readWith withMetric root step.Id resultFile
        else
            Error
                "the analyzers did not see everything, because a project does not compile or an analyzer crashed; does the step depend on the one with 'build'?")
    |> Result.bind (fun found ->
        let unknown = found.Findings |> List.tryFind isNotUnderstood

        match ownError result, unknown with
        | Some line, _ -> Error $"it could not do all of its work: {Text.shorten 300 line}"
        | None, Some finding ->
            Error
                $"this version of the gate does not understand a message of {finding.RuleId}: {Text.shorten 300 finding.Message}"
        // It ends with another code when an analyzer gives an error.
        | None, None when
            result.ExitCode = 0
            || found.Findings |> List.exists (fun f -> f.Severity = Severity.Error)
            ->
            // A file can be in several projects.
            Ok
                { found with
                    Findings = found.Findings |> List.distinctBy (fun f -> f.RuleId, f.Location, f.Message)
                }
        | None, None -> Error "it gave no error that explains its exit code")

/// Whether globs leave out a project, by its path from the top of the repository. One that is too long to look at is
/// analyzed.
let isExcluded (globs: Globs.Globs) (path: string) : bool =
    Globs.isWithinLimits path && Globs.isMatch globs path

/// Runs the analyzers on every F# project that is built, except those that `gate.json` leaves out. `top` is the working tree of the change.
let run
    (executable: string, firstArgs: string list)
    (top: string)
    (root: string)
    (solution: string option)
    (analyzers: Analyzers)
    (step: Step)
    : Async<StepResult> =
    async {
        let redact = Redact.forThisProcess ()

        let failed reason output =
            failed step.Id reason output |> redactResult redact

        let! directories = findAnalyzers top analyzers.Paths

        let! projects =
            match directories |> Result.bind (fun _ -> OutputDirectory.forStep root step.Id) with
            | Error reason -> async.Return(Error reason)
            | Ok _ -> findAll root solution step.Id

        let excluded = Globs.create analyzers.Exclude

        // One that is not there stays in, so that the tool fails: its name was not read as it is.
        let isAnalyzed (project: string) =
            let path = Path.GetRelativePath(root, project).Replace('\\', '/')
            not (File.Exists project && isExcluded excluded path)

        match directories, projects |> Result.map (List.filter isAnalyzed) with
        | Error reason, _
        | _, Error reason -> return failed reason []
        | _, Ok [] ->
            return
                failed "the solution has no F# project to look at, or 'exclude' in gate.json leaves out all of them" []
        | Ok directories, Ok projects ->
            let args =
                firstArgs
                @ [ "--project" ]
                @ projects
                @ [ "--analyzers-path" ]
                @ directories
                @ [ "--code-root"; root; "--report"; $".gate/run/{step.Id}/{resultFile}" ]

            match! runDotnet root step.Timeout executable args with
            | Error e -> return failed (Process.describe e) []
            | Ok result when isMissingTool Tools.fsharpAnalyzers.Command result ->
                return
                    failed
                        ("GATE002: fsharp-analyzers is not installed; use `dotnet tool restore` or "
                         + "`dotnet tool install fsharp-analyzers`")
                        (lastLines redact result)
            | Ok result ->
                match readResult root step result with
                | Error reason ->
                    return
                        failed
                            $"{reason} (fsharp-analyzers ended with exit code {result.ExitCode})"
                            (lastLines redact result)
                | Ok found ->
                    return
                        { failed "" [] with
                            Outcome = Finished
                            Findings = found.Findings
                            Rules = found.Rules @ (measured |> List.map (fst >> Hints.rule))
                            Unplaced = found.Unplaced
                            Duration = result.Duration
                        }
                        |> redactResult redact
    }
