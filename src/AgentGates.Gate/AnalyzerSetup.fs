/// Installs what the step `fsharp-analyzers` needs, for `gate init --fsharp-analyzers` (ADR-033).
module AgentGates.Gate.AnalyzerSetup

open System
open System.IO
open System.Text.Json
open System.Xml
open AgentGates.Core
open AgentGates.Core.Process

let toolVersion = Tools.fsharpAnalyzersVersion

/// The version that fits the tool.
let packageVersion = "0.2.0"

/// What it uses of the computer.
type Host =
    {
        /// Runs `dotnet` with these arguments at the top of the repository, and gives its output.
        Dotnet: string list -> Async<Result<string, string>>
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
                    | Ok result when result.ExitCode = 0 -> return Ok(redact result.StdOut)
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
    // How deep the element for the package is, while the reader is in it.
    let mutable inside: int option = None

    let addVersion (version: string) =
        // The same version, and no other one.
        versions.Add(version.Trim().TrimStart('[').TrimEnd(']'))

    let isPackage (value: string) =
        value.Split ';'
        |> Array.exists (fun name ->
            name.Trim().Equals(FSharpAnalyzersStep.package, StringComparison.OrdinalIgnoreCase))

    // MSBuild takes names of properties and metadata in any case.
    let isOneOf (names: string list) (name: string) =
        names
        |> List.exists (fun n -> n.Equals(name, StringComparison.OrdinalIgnoreCase))

    let attributes (reader: XmlReader) =
        [
            for i in 0 .. reader.AttributeCount - 1 do
                reader.MoveToAttribute i
                reader.LocalName, reader.Value

            reader.MoveToElement() |> ignore
        ]

    let references = [ "PackageReference"; "GlobalPackageReference" ]
    let versionNames = [ "Version"; "VersionOverride" ]

    let visit (reader: XmlReader) =
        if inside |> Option.exists (fun depth -> reader.Depth <= depth) then
            inside <- None

        let name = reader.LocalName

        if isOneOf ("PackageVersion" :: references) name then
            let attributes = attributes reader

            let names (attribute: string) =
                attributes
                |> List.exists (fun (name, value) -> isOneOf [ attribute ] name && isPackage value)

            if names "Include" || names "Update" then
                isUsed <- isUsed || (isOneOf references name && names "Include")
                inside <- Some reader.Depth

                attributes
                |> List.filter (fst >> isOneOf versionNames)
                |> List.iter (snd >> addVersion)

            false
        elif inside.IsSome && isOneOf versionNames name then
            addVersion (reader.ReadElementContentAsString())
            true
        else
            false

    match XmlInput.read text visit with
    | Ok() -> isUsed, List.ofSeq versions
    | Error _ -> false, []

/// Where a file that git named really is, when that is in the repository. `root` is the one of git.
let inside (root: string) (path: string) : Result<string, string> =
    Paths.ofGitPath path
    |> Result.bind (Paths.resolveWithin root)
    |> Result.map Paths.canonicalRoot
    |> Result.mapError Paths.describe

/// Why a file is refused that is a symbolic link, or behind one, to a place outside of the repository.
let whyOutside (root: string) (path: string) : string option =
    match Paths.ofGitPath path |> Result.bind (Paths.resolveWithin root) with
    | Error(Paths.SymlinkEscape _) -> Some $"{path} is a symbolic link or behind one, and leads out of the repository"
    | Error _
    | Ok _ -> None

/// The text of a file, or nothing when it is no ordinary file, too large for one of a project, or not in the repository.
let private read (root: string) (path: string) : string =
    try
        inside root path
        |> Result.bind SarifInput.readOrdinary
        |> Result.defaultValue ""
    with
    | :? IOException
    | :? UnauthorizedAccessException -> ""

/// Why a file cannot be read, if so. What it says about the package would not be seen.
let private whyUnreadable (root: string) (path: string) : string option =
    try
        match inside root path with
        | Error reason -> Some $"{path} cannot be read: {reason}"
        | Ok file when (FileInfo file).Length = 0L -> None
        | Ok file ->
            match SarifInput.readOrdinary file with
            | Ok _ -> None
            | Error reason -> Some $"{path} cannot be read: {reason}"
    with
    | :? IOException
    | :? UnauthorizedAccessException as ex -> Some $"{path} cannot be read: {ex.Message}"

let private isShared (path: string) =
    hasExtension ".props" path || hasExtension ".targets" path

/// The versions of the package that these files of the repository name, and the file that refers to it.
let private packageUse (root: string) (files: string list) : string option * string list =
    let uses = files |> List.map (fun path -> path, packageIn (read root path))

    uses |> List.tryFind (snd >> fst) |> Option.map fst, uses |> List.collect (snd >> snd) |> List.distinct

/// The versions of the package that the repository uses; None when no project refers to it.
let usedVersions (root: string) (files: string list) : string list option =
    let user, versions =
        files
        |> List.filter (fun path -> isShared path || hasExtension ".fsproj" path)
        |> packageUse root

    user |> Option.map (fun _ -> versions)

/// The file for central package versions, if the project uses one: `dotnet add package` writes to it. The project can
/// name any file for it, and MSBuild also takes that of a directory above the repository.
let private centralFile (host: Host) (project: string) : Async<Result<string option, string>> =
    async {
        match!
            host.Dotnet
                [
                    "msbuild"
                    $"./{project}"
                    "-getProperty:ManagePackageVersionsCentrally"
                    "-getProperty:DirectoryPackagesPropsPath"
                ]
        with
        | Error reason -> return Error reason
        | Ok output ->
            try
                use document = JsonDocument.Parse output
                let properties = document.RootElement.GetProperty "Properties"

                let value (name: string) =
                    properties.GetProperty(name).GetString()

                let isCentral =
                    (value "ManagePackageVersionsCentrally").Equals("true", StringComparison.OrdinalIgnoreCase)

                return
                    match isCentral, value "DirectoryPackagesPropsPath" with
                    | false, _ -> Ok None
                    | true, "" -> Error $"{project} uses central package versions, but has no Directory.Packages.props"
                    | true, file -> Ok(Some file)
            with
            | :? JsonException
            | :? InvalidOperationException
            | :? Collections.Generic.KeyNotFoundException ->
                return Error $"dotnet msbuild does not say where {project} has its package versions"
    }

/// An address without what can have a password or a key: the part before the host, and that after a question mark.
let private withoutSecrets (source: string) : string =
    match Uri.TryCreate(source, UriKind.Absolute) with
    | true, address when address.Scheme = Uri.UriSchemeHttps || address.Scheme = Uri.UriSchemeHttp ->
        address.GetComponents(UriComponents.SchemeAndServer ||| UriComponents.Path, UriFormat.UriEscaped)
    | _ -> source

/// The package sources that are on, for the person who has to trust them.
let private sources (host: Host) : Async<string> =
    async {
        match! host.Dotnet [ "nuget"; "list"; "source"; "--format"; "short" ] with
        | Error _ -> return "Look at the package sources with `dotnet nuget list source`."
        | Ok output ->
            let names =
                Text.splitLines output
                |> List.map _.Trim()
                // The marks before the address: enabled, and of the machine.
                |> List.filter (fun line -> line.StartsWith("E ") || line.StartsWith("EM "))
                |> List.map (fun line -> withoutSecrets (line.Substring(line.IndexOf ' ' + 1).Trim()))
                |> String.concat ", "

            return $"The package sources of this repository are {names}."
    }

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
    let isTests (path: string) =
        FSharpAnalyzersStep.isTestProject (read root path)

    let shared = files |> List.filter isShared

    /// Files that `dotnet` can make, too: a project that asks for a lock file gets one.
    let lockFiles =
        files
        |> List.filter (fun path -> hasExtension ".fsproj" path || hasExtension ".csproj" path)
        |> List.map (fun path -> Path.Combine(Path.GetDirectoryName path, "packages.lock.json").Replace('\\', '/'))
        |> List.append (files |> List.filter (isNamed "packages.lock.json"))
        |> List.distinct

    /// The one version, or why it is another.
    let checkVersion (what: string) (wanted: string) (found: string list) =
        match found |> List.tryFind ((<>) wanted) with
        | None -> Ok()
        | Some version ->
            Error
                $"{what} is there with version {version}, and this gate sets up {wanted}; change the version, or write the step yourself (docs/gate.md)"

    let refuseLinks (paths: string list) =
        match paths |> List.tryFind (fun path -> isLink (Path.Combine(root, path))) with
        | Some link -> Error $"{link} is a symbolic link"
        | None -> Ok()

    let toolVersions () =
        toolManifests
        |> List.map (toolVersionIn root)
        |> List.fold
            (fun all version ->
                all
                |> Result.bind (fun all -> version |> Result.map (fun v -> all @ Option.toList v)))
            (Ok [])

    let notLookedAt (project: string) =
        $"{solution} names {project}, which git does not list. It was not looked at for the package or its version."

    /// The project that has or gets the package, whether the tool and the package are there, and the projects that git
    /// does not list.
    let prepare (projects: string list) =
        let named =
            projects
            |> List.map (fun path -> Path.GetRelativePath(root, path).Replace('\\', '/'))

        // A link inside the repository leads to a project that git lists by its own name.
        let listed (path: string) =
            inside root path
            |> Result.toOption
            |> Option.map (fun real -> Path.GetRelativePath(root, real).Replace('\\', '/'))
            |> Option.toList
            |> List.append [ path ]
            |> List.tryFind (fun path -> List.contains path files)

        let projects = named |> List.choose listed |> List.distinct
        let unlisted = named |> List.filter (listed >> Option.isNone)

        let unreadable =
            // git does not list what is behind a link, but the solution can name it.
            named
            |> List.tryPick (whyOutside root)
            |> Option.orElseWith (fun () -> projects @ shared |> List.tryPick (whyUnreadable root))

        let chosen =
            projects
            |> List.filter (isTests >> not)
            |> List.sortBy (fun path -> path |> Seq.filter ((=) '/') |> Seq.length, path)
            |> List.tryHead

        match unreadable, chosen with
        | Some reason, _ -> Error reason
        | None, None ->
            $"{solution} has no F# project without tests, which the analyzers need"
            :: List.map notLookedAt unlisted
            |> String.concat "\n"
            |> Error
        | None, Some chosen ->
            let user, versions = packageUse root (projects @ shared)

            let project =
                user |> Option.filter (hasExtension ".fsproj") |> Option.defaultValue chosen

            refuseLinks (project :: ".config" :: toolManifests @ lockFiles)
            |> Result.bind toolVersions
            |> Result.bind (fun toolVersions ->
                checkVersion "the tool fsharp-analyzers" toolVersion toolVersions
                |> Result.bind (fun () -> checkVersion FSharpAnalyzersStep.package packageVersion versions)
                |> Result.map (fun () -> project, not toolVersions.IsEmpty, user.IsSome, unlisted))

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
                | Ok _ -> return! runAll others
        }

    let checkCentralFile (project: string) =
        async {
            match! centralFile host project with
            | Error reason -> return Error reason
            | Ok None -> return Ok()
            | Ok(Some file) ->
                let relative = Path.GetRelativePath(root, file).Replace('\\', '/')

                return
                    // Only these are read for another version, and put back.
                    if List.contains relative shared then
                        refuseLinks [ relative ]
                    else
                        Error
                            $"the package versions of {project} are in {relative}, which is not a .props or .targets file of this repository; add {FSharpAnalyzersStep.package} {packageVersion} yourself (docs/gate.md)"
        }

    let whatItDid (project: string) (hasTool: bool) (hasPackage: bool) (sources: string) =
        [
            if hasTool then
                "Restored the tools of the tool manifest."
            else
                $"Installed the tool fsharp-analyzers {toolVersion}."

            if hasPackage then
                $"Restored {project}, which has {FSharpAnalyzersStep.package}."
            else
                $"Added {FSharpAnalyzersStep.package} {packageVersion} to {project}."

            sources
        ]

    async {
        match! FSharpAnalyzersStep.findProjects root (Some solution) with
        | Error reason -> return Error reason
        | Ok projects ->
            match prepare projects with
            | Error reason -> return Error reason
            | Ok(project, hasTool, hasPackage, unlisted) ->
                match! checkCentralFile project with
                | Error reason -> return Error reason
                | Ok() ->
                    let canChange =
                        toolManifests
                        @ [ Config.defaultName; ".gitignore"; project ]
                        @ shared
                        @ lockFiles

                    // Also said when it fails: a package can be on the computer already then.
                    let! sources = sources host

                    let! result =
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
                                    | Tools.Missing _, _ ->
                                        return Error "fsharp-analyzers is not there after it was installed"
                                    | Tools.Broken reason, _ -> return Error $"fsharp-analyzers does not work: {reason}"
                                    | _, Error reason -> return Error reason
                                    | Tools.Available, Ok _ ->
                                        let done' = whatItDid project hasTool hasPackage sources
                                        return! rest path (done' @ List.map notLookedAt unlisted)
                            })

                    return result |> Result.mapError (fun reason -> $"{reason}\n{sources}")
    }
