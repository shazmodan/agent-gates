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

/// The F# projects of the solution, as full paths. Without a solution, what `dotnet build` would find.
let findProjects (root: string) (solution: string option) : Async<Result<string list, string>> =
    let listNames (args: string list) (directory: string) =
        async {
            match! runDotnet root (TimeSpan.FromMinutes 2.0) "dotnet" ([ "sln" ] @ args @ [ "list" ]) with
            | Error e -> return Error(Process.describe e)
            | Ok result when result.ExitCode <> 0 ->
                return Error $"dotnet sln list ended with exit code {result.ExitCode}"
            | Ok result ->
                // A space at the start or the end of a name makes it another one, but not on every system.
                let names =
                    Text.splitLines result.StdOut
                    |> List.filter (fun name -> hasExtension ".fsproj" (name.TrimEnd()))

                return
                    match names |> List.tryFind (fun name -> name.Trim() <> name) with
                    | Some name -> Error $"the solution has a path with a space at its start or end: '{name}'"
                    | None ->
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

/// The directory of a path of git, which is empty at the top of the repository.
let private parentOf (path: string) : string =
    path.Substring(0, max 0 (path.LastIndexOf '/'))

/// Whether globs leave out a project, by its path from the top of the repository. One that is too long to look at is
/// analyzed.
let isExcluded (globs: Globs.Globs) (path: string) : bool =
    Globs.isWithinLimits path && Globs.isMatch globs path

/// The rule for a project that nothing looks at.
let private projectNotLookedAt = "GATE050"

/// The rule for a file that nothing looks at.
let private fileNotLookedAt = "GATE051"

let private seenFile =
    Regex(
        @"^\[[0-9:.]+\] \[FSharp\.Analyzers\.Cli\] info: Running analyzers for (.+)$",
        RegexOptions.CultureInvariant ||| RegexOptions.NonBacktracking
    )

/// The files that the tool says that it looked at, as it writes them with `--verbosity d`. Only full paths, exactly as
/// they are written: anything else could stand for another file.
let seenFiles (output: string) : string list =
    output.Split '\n'
    |> List.ofArray
    |> List.map (fun line ->
        if line.EndsWith '\r' then
            line.Substring(0, line.Length - 1)
        else
            line)
    |> List.map seenFile.Match
    |> List.filter _.Success
    |> List.map _.Groups[1].Value
    |> List.filter (fun path -> path.Length <= Paths.maxFindLength && Path.IsPathFullyQualified path)
    |> List.distinct

/// A name in which other characters than those of ASCII do not count.
let private plainName (path: string) =
    Regex.Replace(path, @"[^\x00-\x7F]+", "?", RegexOptions.CultureInvariant)

/// A set of full paths, which are compared as the file system does.
let private pathSet (paths: string seq) =
    let comparer =
        if OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() then
            StringComparer.OrdinalIgnoreCase
        else
            StringComparer.Ordinal

    Collections.Generic.HashSet<string>(paths, comparer)

/// A project or file that nothing looks at. The fingerprint is its own, so that it does not follow a new name of the
/// file: code could move to the name of an old one that nothing looked at. `content` makes it another finding too.
let private notLookedAt (rule: string) (message: string) (path: string) (content: string) : Finding =
    {
        Tool = "gate"
        RuleId = rule
        Severity = Severity.Error
        Message = message
        Location = Some(fileLocation path)
        Fingerprint = $"{rule}|{path}|{content}"
        Properties = Map.empty
    }

/// Whether the tool looked at a file, by its full path. `listed` are the full paths of all F# files.
let private isSeenIn (listed: string list) (seen: string list) : string -> bool =
    // A project can have its files through a link: git has other names then.
    let exact =
        pathSet (seen |> List.collect (fun path -> [ path; Paths.canonicalRoot path ]))

    // On Windows the tool writes in the code page of the console, and other characters are lost. What is left of a name
    // only counts when no other file has the same.
    let plain = pathSet (seen |> List.map plainName)

    let shared =
        listed
        |> List.countBy (fun path -> (plainName path).ToUpperInvariant())
        |> List.filter (fun (_, count) -> count > 1)
        |> List.map fst
        |> pathSet

    fun path ->
        let name = plainName path

        exact.Contains path
        || exact.Contains(Paths.canonicalRoot path)
        || (OperatingSystem.IsWindows()
            && name <> path
            && plain.Contains name
            && not (shared.Contains name))

/// The content of a file, for a finding that is another one when the content changes.
let private contentOf (path: string) =
    try
        use stream = File.OpenRead path
        Convert.ToHexString(SHA256.HashData stream)
    with
    | :? IOException
    | :? UnauthorizedAccessException -> "unreadable"

/// Whether one of these is in the directory of a path, or in the nearest one above it that has a project.
let private isBelow (projectsIn: Collections.Generic.IDictionary<string, bool>) (path: string) : bool =
    let rec look (directory: string) =
        match projectsIn.TryGetValue directory with
        | true, found -> found
        | false, _ -> directory <> "" && look (parentOf directory)

    look (parentOf path)

/// The F# projects of the repository that are not among those that the solution names, and the F# files that the
/// analyzers did not see, except what `gate.json` leaves out. A project that another one refers to is built, and a
/// file can be there only for the build. Nothing asks MSBuild whether that is so: a project can give another answer to
/// a tool than to the build (ADR-042, ADR-044). `named` are the projects that the solution names and `gate.json` does
/// not leave out, and `seen` the files that the tool looked at.
let private findUnseen (repo: Git.Repo) (excluded: Globs.Globs) (named: string list) (seen: string list) =
    async {
        let root = Git.repoRoot repo
        let! tracked = Git.listFiles repo None
        let! untracked = Git.untrackedFiles repo

        let find (listed: string list) =
            let fullPath (path: string) =
                Path.GetFullPath(Path.Combine(root, path))

            let withExtension extension =
                listed
                // git still lists a file that was deleted.
                |> List.filter (fun path -> hasExtension extension path && File.Exists(fullPath path))

            // The solution can name a project through a link. A link that git lists is another project: it can be built
            // with other shared files.
            let named =
                pathSet (named |> List.collect (fun path -> [ path; Paths.canonicalRoot path ]))

            let projects = withExtension ".fsproj"
            let files = withExtension ".fs"

            // Where only projects are that `gate.json` leaves out.
            let leftOut =
                projects
                |> List.groupBy parentOf
                |> List.map (fun (directory, projects) -> directory, List.forall (isExcluded excluded) projects)
                |> dict

            let isSeen = isSeenIn (files |> List.map fullPath) seen

            [
                for path in projects do
                    if not (named.Contains(fullPath path) || isExcluded excluded path) then
                        notLookedAt
                            projectNotLookedAt
                            "no analyzer looks at this F# project, because the solution does not name it"
                            path
                            ""

                for path in files do
                    if
                        not (isBelow leftOut path || isExcluded excluded path)
                        && not (isSeen (fullPath path))
                    then
                        notLookedAt
                            fileNotLookedAt
                            "no analyzer looked at this F# file: no project has it, or only under a condition that was false for them"
                            path
                            (contentOf (fullPath path))
            ]

        return
            match tracked, untracked with
            | Error e, _
            | _, Error e -> Error(Git.describe e)
            | Ok tracked, Ok untracked ->
                let listed = tracked @ (untracked |> List.map _.Value) |> List.distinct

                // The end of such a name would be a line of its own in the output of the tool.
                match listed |> List.tryFind (fun path -> path.Contains '\n' || path.Contains '\r') with
                | Some path ->
                    Error
                        $"a file name has a line break, so it is not clear which files the tool looked at: {Text.sanitizeForTerminal path}"
                | None -> Ok(find listed)
    }

/// Runs the analyzers on every F# project of the solution, except those that `gate.json` leaves out, and reports the
/// other ones in the repository. `top` is the working tree of the change, and `repo` the one to look at.
let run
    (executable: string, firstArgs: string list)
    (top: string)
    (repo: Git.Repo)
    (solution: string option)
    (analyzers: Analyzers)
    (step: Step)
    : Async<StepResult> =
    async {
        let root = Git.repoRoot repo
        let redact = Redact.forThisProcess ()

        let failed reason output =
            failed step.Id reason output |> redactResult redact

        let! directories = findAnalyzers top analyzers.Paths

        let! projects =
            match directories with
            | Error reason -> async.Return(Error reason)
            | Ok _ -> findProjects root solution

        let excluded = Globs.create analyzers.Exclude

        // One that is not there stays in, so that the tool fails: its name was not read as it is.
        let isAnalyzed (project: string) =
            let path = Path.GetRelativePath(root, project).Replace('\\', '/')
            not (File.Exists project && isExcluded excluded path)

        match directories, projects |> Result.map (List.filter isAnalyzed), OutputDirectory.forStep root step.Id with
        | Error reason, _, _
        | _, Error reason, _
        | _, _, Error reason -> return failed reason []
        | _, Ok [], _ ->
            return
                failed "the solution has no F# project to look at, or 'exclude' in gate.json leaves out all of them" []
        | Ok directories, Ok projects, Ok _ ->
            let args =
                firstArgs
                @ [ "--project" ]
                @ projects
                @ [ "--analyzers-path" ]
                @ directories
                @ [ "--code-root"; root; "--report"; $".gate/run/{step.Id}/{resultFile}" ]
                // It names the files that it looks at then.
                @ [ "--verbosity"; "d" ]

            match! runDotnet root step.Timeout executable args with
            | Error e -> return failed (Process.describe e) []
            | Ok result when isMissingTool Tools.fsharpAnalyzers.Command result ->
                return
                    failed
                        ("GATE002: fsharp-analyzers is not installed; use `dotnet tool restore` or "
                         + "`dotnet tool install fsharp-analyzers`")
                        (lastLines redact result)
            | Ok result ->
                let seen = seenFiles result.StdOut

                let read =
                    readResult root step result
                    |> Result.bind (fun found ->
                        // Every project has files, such as those that the build makes.
                        if seen.IsEmpty then
                            Error "it does not say which files it looked at"
                        // The tool also writes the messages, and one can have a line break.
                        elif found.Findings |> List.exists _.Message.Contains("Running analyzers for ") then
                            Error "a message of an analyzer looks like a line of the tool"
                        else
                            Ok found)

                match read with
                | Error reason ->
                    return
                        failed
                            $"{reason} (fsharp-analyzers ended with exit code {result.ExitCode})"
                            (lastLines redact result)
                | Ok found ->
                    let! unseen = findUnseen repo excluded (projects |> List.map Path.GetFullPath) seen

                    match unseen with
                    | Error reason -> return failed reason []
                    | Ok unseen ->
                        return
                            { failed "" [] with
                                Outcome = Finished
                                Findings = found.Findings @ unseen
                                Rules =
                                    found.Rules
                                    @ (projectNotLookedAt :: fileNotLookedAt :: (measured |> List.map fst)
                                       |> List.map Hints.rule)
                                Unplaced = found.Unplaced
                                Duration = result.Duration
                            }
                            |> redactResult redact
    }
