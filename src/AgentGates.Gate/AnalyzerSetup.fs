/// Installs what the step `fsharp-analyzers` needs, for `gate init --fsharp-analyzers` (ADR-033).
module AgentGates.Gate.AnalyzerSetup

open System
open System.IO
open System.Text.Json
open System.Xml
open AgentGates.Core
open AgentGates.Core.Process

/// The versions that fit together: analyzers only load in a tool with the same version of their SDK.
let toolVersion = "0.43.1"

let packageVersion = "0.1.1"

/// What it uses of the computer.
type Host =
    {
        /// Runs `dotnet` with these arguments at the top of the repository.
        Dotnet: string list -> Async<Result<unit, string>>
        Find: Tools.Tool -> Async<Tools.State>
        /// Where the analyzers of `gate.json` are, or why they cannot be used.
        FindAnalyzers: string list -> Async<Result<string list, string>>
    }

/// The real one.
let hostFor (root: string) : Host =
    let redact = Redact.forThisProcess ()

    {
        Dotnet =
            fun args ->
                async {
                    match! FSharpAnalyzersStep.runDotnet root (TimeSpan.FromMinutes 10.0) "dotnet" args with
                    | Error e -> return Error(Process.describe e)
                    | Ok result when result.ExitCode = 0 -> return Ok()
                    | Ok result ->
                        let command = String.concat " " args

                        return
                            $"`dotnet {command}` ended with exit code {result.ExitCode}"
                            :: Step.lastLines redact result
                            |> String.concat "\n"
                            |> Error
                }
        Find = Tools.find root
        FindAnalyzers = FSharpAnalyzersStep.findAnalyzers root
    }

let private toolManifests = [ "dotnet-tools.json"; ".config/dotnet-tools.json" ]

let private isNamed (name: string) (path: string) =
    Path.GetFileName(path).Equals(name, StringComparison.OrdinalIgnoreCase)

let private hasExtension (extension: string) (path: string) =
    path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)

let private isLink (path: string) = not (isNull (FileInfo path).LinkTarget)

/// Runs the work, and puts these files back as they were unless it succeeds. One that was not there is deleted.
let private orPutBack
    (root: string)
    (files: string list)
    (work: Async<Result<'T, string>>)
    : Async<Result<'T, string>> =
    let hadConfig = Directory.Exists(Path.Combine(root, ".config"))

    let saved =
        files
        |> List.distinct
        |> List.map (fun path -> Path.Combine(root, path))
        |> List.filter (isLink >> not)
        |> List.map (fun path ->
            path,
            (if File.Exists path then
                 Some(File.ReadAllBytes path)
             else
                 None))

    let attempt (path: string) (action: unit -> unit) =
        try
            action ()
            None
        with
        | :? IOException
        | :? UnauthorizedAccessException -> Some(Path.GetRelativePath(root, path))

    let putBack () : string list =
        [
            for path, before in saved do
                attempt path (fun () ->
                    match before with
                    | None ->
                        if File.Exists path then
                            File.Delete path
                    | Some bytes ->
                        if not (File.Exists path && (File.ReadAllBytes path).AsSpan().SequenceEqual bytes) then
                            File.WriteAllBytes(path, bytes))

            let config = Path.Combine(root, ".config")

            if not hadConfig && Directory.Exists config then
                attempt config (fun () ->
                    if Seq.isEmpty (Directory.EnumerateFileSystemEntries config) then
                        Directory.Delete config)
        ]
        |> List.choose id

    async {
        let isSettled = ref false

        try
            let! result = work
            isSettled.Value <- true

            return
                match result with
                | Ok _ -> result
                | Error reason ->
                    match putBack () with
                    | [] -> result
                    | failed ->
                        let names = String.concat ", " failed
                        Error $"{reason}\nThese files could not be put back as they were: {names}"
        finally
            // It was cancelled, or something unexpected happened.
            if not isSettled.Value then
                putBack () |> ignore
    }

/// The version of the tool in a manifest, if it is there.
let private toolVersionIn (root: string) (path: string) : Result<string option, string> =
    let file = Path.Combine(root, path)

    if not (File.Exists file) then
        Ok None
    else
        try
            use document = JsonDocument.Parse(File.ReadAllText file)

            match document.RootElement.TryGetProperty "tools" with
            | false, _ -> Ok None
            | true, tools ->
                tools.EnumerateObject()
                |> Seq.tryFind (fun tool ->
                    tool.Name.Equals(Tools.fsharpAnalyzers.Package, StringComparison.OrdinalIgnoreCase))
                |> Option.map (fun tool -> tool.Value.GetProperty("version").GetString())
                |> Ok
        with
        | :? JsonException
        | :? InvalidOperationException
        | :? Collections.Generic.KeyNotFoundException -> Error $"{path} is not a valid tool manifest"

/// Whether a project or one of its shared files refers to the package, and the versions that they name for it.
let private packageIn (text: string) : bool * string list =
    let mutable isUsed = false
    let versions = ResizeArray<string>()

    let visit (reader: XmlReader) =
        let isReference = reader.LocalName = "PackageReference"

        if
            (isReference || reader.LocalName = "PackageVersion")
            && FSharpAnalyzersStep.package.Equals(reader.GetAttribute "Include", StringComparison.OrdinalIgnoreCase)
        then
            isUsed <- isUsed || isReference

            [ "Version"; "VersionOverride" ]
            |> List.map reader.GetAttribute
            |> List.filter (isNull >> not)
            |> List.iter versions.Add

        false

    match XmlInput.read text visit with
    | Ok() -> isUsed, List.ofSeq versions
    | Error _ -> false, []

/// Installs the tool and the package, or restores them when they are there, then does the rest of the work with the
/// path of the analyzers for `gate.json`, and what it did. `files` are those of the repository. When anything fails,
/// all files are as before.
let run
    (host: Host)
    (root: string)
    (files: string list)
    (solution: string)
    (rest: string -> string list -> Async<Result<'T, string>>)
    : Async<Result<'T, string>> =
    let read (path: string) =
        File.ReadAllText(Path.Combine(root, path))

    let chooseProject (projects: string list) =
        projects
        |> List.map (fun path -> Path.GetRelativePath(root, path).Replace('\\', '/'))
        |> List.filter (fun path -> List.contains path files && not (FSharpAnalyzersStep.isTestProject (read path)))
        |> List.sortBy (fun path -> path |> Seq.filter ((=) '/') |> Seq.length, path)
        |> List.tryHead

    /// The one version, or why it is another.
    let checkVersion (what: string) (wanted: string) (found: string list) =
        match found |> List.tryFind ((<>) wanted) with
        | None -> Ok()
        | Some version ->
            Error
                $"{what} is there with version {version}, and this gate sets up {wanted}; change the version, or write the step yourself (docs/gate.md)"

    let install (project: string) (hasTool: bool) (hasPackage: bool) =
        [
            if hasTool then
                [ "tool"; "restore" ]
            else
                if not (toolManifests |> List.exists (fun path -> File.Exists(Path.Combine(root, path)))) then
                    [ "new"; "tool-manifest" ]

                [ "tool"; "install"; Tools.fsharpAnalyzers.Package; "--version"; toolVersion ]

            // A name can start with '-'.
            if hasPackage then
                [ "restore"; $"./{project}" ]
            else
                // It sets PrivateAssets itself, and knows central package versions.
                [
                    "add"
                    $"./{project}"
                    "package"
                    FSharpAnalyzersStep.package
                    "--version"
                    packageVersion
                ]
        ]

    let path =
        $"{Config.nugetPlaceholder}/{FSharpAnalyzersStep.package.ToLowerInvariant()}/{packageVersion}/analyzers/dotnet/fs"

    let rec runAll (commands: string list list) =
        async {
            match commands with
            | [] -> return Ok()
            | command :: others ->
                match! host.Dotnet command with
                | Error reason -> return Error reason
                | Ok() -> return! runAll others
        }

    async {
        let! projects = FSharpAnalyzersStep.findProjects root (Some solution)

        let shared =
            files
            |> List.filter (fun path -> hasExtension ".props" path || hasExtension ".targets" path)

        let prepared =
            projects
            |> Result.map chooseProject
            |> Result.bind (function
                | Some project -> Ok project
                | None -> Error $"{solution} has no F# project without tests, which the analyzers need")
            |> Result.bind (fun project ->
                let written =
                    [
                        project
                        ".config"
                        yield! toolManifests
                        yield! files |> List.filter (isNamed "Directory.Packages.props")
                        yield! files |> List.filter (isNamed "packages.lock.json")
                    ]

                match written |> List.tryFind (fun path -> isLink (Path.Combine(root, path))) with
                | Some link -> Error $"{link} is a symbolic link"
                | None -> Ok project)
            |> Result.bind (fun project ->
                toolManifests
                |> List.map (toolVersionIn root)
                |> List.fold
                    (fun all version ->
                        Result.bind (fun all -> version |> Result.map (fun v -> all @ Option.toList v)) all)
                    (Ok [])
                |> Result.map (fun toolVersions -> project, toolVersions))
            |> Result.bind (fun (project, toolVersions) ->
                let uses =
                    files
                    |> List.filter (hasExtension ".fsproj")
                    |> List.append shared
                    |> List.map (fun path -> path, packageIn (read path))

                let holder = uses |> List.tryFind (snd >> fst) |> Option.map fst

                checkVersion "the tool fsharp-analyzers" toolVersion toolVersions
                |> Result.bind (fun () ->
                    checkVersion FSharpAnalyzersStep.package packageVersion (uses |> List.collect (snd >> snd)))
                |> Result.map (fun () ->
                    let project =
                        holder |> Option.filter (hasExtension ".fsproj") |> Option.defaultValue project

                    project, not toolVersions.IsEmpty, holder.IsSome))

        match prepared with
        | Error reason -> return Error reason
        | Ok(project, hasTool, hasPackage) ->
            let canChange =
                [
                    yield! toolManifests
                    Config.defaultName
                    ".gitignore"
                    project
                    yield! shared
                    yield! files |> List.filter (isNamed "packages.lock.json")
                ]

            return!
                orPutBack
                    root
                    canChange
                    (async {
                        match! runAll (install project hasTool hasPackage) with
                        | Error reason -> return Error reason
                        | Ok() ->
                            let! tool = host.Find Tools.fsharpAnalyzers
                            let! analyzers = host.FindAnalyzers [ path ]

                            match tool, analyzers with
                            | Tools.Missing _, _ -> return Error "fsharp-analyzers is not there after it was installed"
                            | Tools.Broken reason, _ -> return Error $"fsharp-analyzers does not work: {reason}"
                            | _, Error reason -> return Error reason
                            | Tools.Available, Ok _ ->
                                return!
                                    rest
                                        path
                                        [
                                            if not hasTool then
                                                $"Installed the tool fsharp-analyzers {toolVersion}."

                                            if not hasPackage then
                                                $"Added {FSharpAnalyzersStep.package} {packageVersion} to {project}."
                                        ]
                    })
    }
