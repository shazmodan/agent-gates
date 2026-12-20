/// Reads project files (MSBuild XML) and solutions without evaluating them. Pure.
module AgentGates.ChangeGuard.MsBuildScan

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Text.RegularExpressions
open System.Xml
open AgentGates.Core.Findings
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.Scanning

// ---- Values ----

/// Decodes MSBuild's escapes: `%3B` is a semicolon that does not separate.
let unescape (text: string) : string =
    if not (text.Contains '%') then
        text
    else
        let sb = StringBuilder(text.Length)
        let mutable i = 0

        while i < text.Length do
            if
                text[i] = '%'
                && i + 2 < text.Length
                && Char.IsAsciiHexDigit text[i + 1]
                && Char.IsAsciiHexDigit text[i + 2]
            then
                sb.Append(char (Convert.ToInt32(text.Substring(i + 1, 2), 16))) |> ignore
                i <- i + 3
            else
                sb.Append text[i] |> ignore
                i <- i + 1

        sb.ToString()

/// The parts of a list such as `a;b`, without empty ones. Still escaped.
let splitList (value: string) : string list =
    value.Split(';', StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
    |> List.ofArray

/// The parts of a list of warning codes, which commas and white space separate too.
let splitCodes (value: string) : string list =
    (unescape value).Split([| ';'; ','; ' '; '\t'; '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
    |> List.ofArray

/// The directory of a path, with '/' at the end; "" at the top.
let directoryOf (path: string) : string =
    path.Substring(0, path.LastIndexOf '/' + 1)

/// A path relative to a directory (from `directoryOf`) as a repository-relative path. None when it is
/// absolute or leads out of the repository.
let resolve (directory: string) (relative: string) : string option =
    let relative = relative.Replace('\\', '/')

    if relative.StartsWith '/' || relative.Contains ':' then
        None
    else
        let segments = List<string>()
        let mutable isInside = true

        for segment in (directory + relative).Split '/' do
            match segment with
            | ""
            | "." -> ()
            | ".." when segments.Count = 0 -> isInside <- false
            | ".." -> segments.RemoveAt(segments.Count - 1)
            | segment -> segments.Add segment

        if isInside && segments.Count > 0 then
            Some(String.Join('/', segments))
        else
            None

// ---- XML ----

/// Deepest nesting of elements. Project files have about ten levels.
let private maxDepth = 100

/// Longest condition kept as it is; a longer one is cut and gets a hash.
let private maxCondition = 2_000

/// Encodings in which everything that matters in a project file is written as in UTF-8. The text was
/// decoded as UTF-8; with another encoding, MSBuild could read something else.
let private isPlainEncoding (name: string) =
    let name = name.ToLowerInvariant()

    name = "utf-8"
    || name = "us-ascii"
    || name = "iso-8859-1"
    || name.StartsWith("windows-125", StringComparison.Ordinal)

/// A condition that is not too long, and differs when the condition does.
let internal boundCondition (condition: string) =
    if condition.Length <= maxCondition then
        condition
    else
        let hash =
            Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes condition)
            |> Convert.ToHexString

        prefix maxCondition condition + "… " + hash.Substring(0, 16)

let private both (outer: string) (inner: string) =
    if outer = "" then boundCondition inner
    elif inner = "" then outer
    else boundCondition $"{outer} and {inner}"

/// An open element.
[<AllowNullLiteral>]
type private Frame
    (name: string, parent: Frame, condition: string, location: Location, attributes: Dictionary<string, string>) =
    member _.Name = name
    member _.Parent = parent
    member _.Condition = condition
    member _.Location = location
    /// With names in lower case. For an item, also its child elements.
    member _.Values = attributes
    member val Text = StringBuilder()
    /// The target or `UsingTask` around the element, or the element itself if it is one.
    member val Target: Frame = null with get, set
    /// Of a target or `UsingTask`: everything in it.
    member val Contents = StringBuilder()
    /// Of a target, as in `MsBuildTarget`.
    member val Tasks = List<string>()
    member val Calls = List<string>()
    member val Changes = List<string>()
    /// Of a target: the items that it adds.
    member val Added = HashSet<string>()

    member _.Value(key: string) =
        match attributes.TryGetValue key with
        | true, value -> value
        | _ -> ""

    member this.ParentName = if isNull parent then "" else parent.Name

/// Reads the elements of a document in the order in which they end. `None` and a reason when it is not
/// well-formed, or not what MSBuild would read.
let private readXml (path: string) (text: string) (onEnd: Frame -> unit) : string option =
    // A lone '\r' ends a line in XML, but not in git. It is white space in both.
    let text = Regex.Replace(text, "\r(?!\n)", " ", RegexOptions.CultureInvariant)

    let settings =
        XmlReaderSettings(
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = int64 text.Length + 1L
        )

    try
        use reader = XmlReader.Create(new StringReader(text), settings)
        let lines = (reader: obj) :?> IXmlLineInfo
        let mutable current: Frame = null
        let mutable problem = None

        while problem.IsNone && reader.Read() do
            match reader.NodeType with
            | XmlNodeType.XmlDeclaration ->
                match reader.GetAttribute "encoding" with
                | null -> ()
                | encoding when isPlainEncoding encoding -> ()
                | _ -> problem <- Some "XML with an encoding other than UTF-8; not scanned"
            | XmlNodeType.Element ->
                if reader.Depth >= maxDepth then
                    problem <- Some "XML is nested too deeply; not scanned"
                else
                    let name = reader.LocalName

                    let location =
                        {
                            Path = path
                            StartLine = lines.LineNumber
                            StartColumn = lines.LinePosition - 1
                            EndLine = lines.LineNumber
                            EndColumn = lines.LinePosition + reader.Name.Length
                        }

                    let isEmpty = reader.IsEmptyElement
                    let attributes = Dictionary<string, string>()

                    while reader.MoveToNextAttribute() do
                        // Names that only differ in case are one to MSBuild.
                        attributes.TryAdd(reader.LocalName.ToLowerInvariant(), reader.Value) |> ignore

                    let outer = if isNull current then "" else current.Condition
                    let name = name.ToLowerInvariant()

                    let condition =
                        match attributes.TryGetValue "condition" with
                        | true, c -> both outer (c.Trim())
                        | _ when name = "otherwise" -> both outer "otherwise"
                        | _ -> outer

                    // Whether a target runs is not known.
                    let condition =
                        if name = "target" then
                            let target =
                                match attributes.TryGetValue "name" with
                                | true, target -> target
                                | _ -> ""

                            both condition $"in target {target}"
                        else
                            condition

                    let frame = Frame(name, current, condition, location, attributes)

                    frame.Target <-
                        if name = "target" || name = "usingtask" then frame
                        elif isNull current then null
                        else current.Target

                    if isEmpty then onEnd frame else current <- frame
            | XmlNodeType.EndElement ->
                onEnd current
                current <- current.Parent
            | XmlNodeType.Text
            | XmlNodeType.CDATA
            | XmlNodeType.SignificantWhitespace when not (isNull current) -> current.Text.Append reader.Value |> ignore
            | _ -> ()

        problem
    with :? XmlException as ex ->
        Some $"XML could not be read; not scanned: {prefix 200 ex.Message}"

/// The item types that the rules look at.
let internal keptItems =
    set
        [
            "compile"
            "compilebefore"
            "compileafter"
            "compilefirst"
            "compilelast"
            "packagereference"
            "packageversion"
            "globalpackagereference"
            "packagedownload"
            "projectreference"
            "globalanalyzerconfigfiles"
            "editorconfigfiles"
        ]

/// Reads a project file: `.csproj`, `.props`, `.targets` and the like.
let scan: Scanner =
    fun path text ->
        let properties = List<MsBuildProperty>()
        let items = List<MsBuildItem>()
        let imports = List<MsBuildImport>()
        let targets = List<MsBuildTarget>()
        let intern = interner ()
        let mutable isProject = false
        let mutable order = 0

        let next () =
            order <- order + 1
            order

        let addProperty (frame: Frame) (name: string) (value: string) =
            properties.Add
                {
                    Name = intern name
                    Value = value
                    Condition = frame.Condition
                    Location = frame.Location
                    Order = next ()
                }

        let addSdk (frame: Frame) (names: string) (version: string) =
            for sdk in splitList names do
                let slash = sdk.IndexOf '/'

                imports.Add
                    {
                        Project = ""
                        Sdk = if slash < 0 then sdk else sdk.Substring(0, slash)
                        SdkVersion = if slash < 0 then version else sdk.Substring(slash + 1)
                        Condition = frame.Condition
                        Location = frame.Location
                        Order = next ()
                    }

        let targetNames (text: string) =
            splitList (text.ToLowerInvariant()) |> List.map _.Trim()

        let onEnd (frame: Frame) =
            let value = frame.Text.ToString().Trim()
            let isInTarget = not (isNull frame.Target) && frame.Target.Name = "target"

            if not (isNull frame.Target) then
                let contents = frame.Target.Contents
                contents.Append(frame.Name).Append('\000').Append(value) |> ignore

                for KeyValue(name, value) in frame.Values |> Seq.sortBy (fun v -> v.Key) do
                    contents.Append('\000').Append(name).Append('=').Append(value) |> ignore

                contents.Append '\n' |> ignore

                if frame.ParentName = "target" then
                    match frame.Name with
                    | "propertygroup"
                    | "itemgroup" -> ()
                    | task ->
                        frame.Target.Tasks.Add task
                        // `CallTarget`, `MSBuild` and `OnError` name targets.
                        frame.Target.Calls.AddRange(
                            targetNames (frame.Value "targets" + ";" + frame.Value "executetargets")
                        )

                if isInTarget && frame.ParentName = "itemgroup" then
                    if frame.Value "include" <> "" then
                        frame.Target.Added.Add frame.Name |> ignore
                    else
                        frame.Target.Changes.Add("@" + frame.Name)
                elif isInTarget && frame.ParentName = "propertygroup" then
                    frame.Target.Changes.Add frame.Name

            match frame.Name, frame.ParentName with
            | "project", "" ->
                isProject <- true
                addSdk frame (frame.Value "sdk") ""

                // They decide what is built, like the properties do.
                for name in [ "initialtargets"; "defaulttargets"; "treataslocalproperty" ] do
                    if frame.Value name <> "" then
                        addProperty frame name (frame.Value name)
            | "sdk", "project" -> addSdk frame (frame.Value "name") (frame.Value "version")
            | "usingtask", _ ->
                // A name that is already used replaces the task of the SDK.
                addProperty
                    frame
                    ("usingtask " + (frame.Value "taskname").Trim().ToLowerInvariant())
                    (frame.Contents.ToString())
            | "target", _ ->
                targets.Add
                    {
                        Name = (frame.Value "name").Trim().ToLowerInvariant()
                        Hooks = targetNames (frame.Value "beforetargets" + ";" + frame.Value "aftertargets")
                        Calls = targetNames (frame.Value "dependsontargets") @ List.ofSeq frame.Calls
                        Tasks = frame.Tasks |> Seq.distinct |> List.ofSeq
                        Changes =
                            frame.Changes
                            |> Seq.distinct
                            |> Seq.filter (fun name -> not (name[0] = '@' && frame.Added.Contains(name.Substring 1)))
                            |> List.ofSeq
                        Text = frame.Contents.ToString()
                        Condition = frame.Condition
                        Location = frame.Location
                        Order = next ()
                    }
            | "import", _ ->
                let project = frame.Value "project"

                if frame.Value "sdk" <> "" then
                    addSdk frame (frame.Value "sdk") (frame.Value "version")

                    // Another file than the usual ones is found from the directory of the SDK.
                    match project.Trim().ToLowerInvariant() with
                    | ""
                    | "sdk.props"
                    | "sdk.targets" -> ()
                    | _ ->
                        imports.Add
                            {
                                Project = "$(SdkDirectory)/" + project
                                Sdk = ""
                                SdkVersion = ""
                                Condition = frame.Condition
                                Location = frame.Location
                                Order = next ()
                            }
                elif project <> "" then
                    imports.Add
                        {
                            Project = project
                            Sdk = ""
                            SdkVersion = ""
                            Condition = frame.Condition
                            Location = frame.Location
                            Order = next ()
                        }
            // What a task gives back is not known.
            | "output", _ when isInTarget ->
                let property = (frame.Value "propertyname").Trim().ToLowerInvariant()

                if property <> "" then
                    frame.Target.Changes.Add property
                    addProperty frame property "$(output)"

                let item = (frame.Value "itemname").Trim().ToLowerInvariant()

                if item <> "" then
                    frame.Target.Added.Add item |> ignore
                    addProperty frame ("@" + item) "$(output)"
            | name, "propertygroup" -> addProperty frame name value
            | name, ("itemgroup" | "itemdefinitiongroup") when keptItems.Contains name ->
                items.Add
                    {
                        Kind = intern name
                        Include = frame.Value "include"
                        Exclude = frame.Value "exclude"
                        Remove = frame.Value "remove"
                        Update = frame.Value "update"
                        Version =
                            match frame.Value "versionoverride", frame.Value "version" with
                            | "", version -> version
                            | version, _ -> version
                        NoWarn = frame.Value "nowarn"
                        IncludeAssets = frame.Value "includeassets"
                        ExcludeAssets = frame.Value "excludeassets"
                        IsDefinition = frame.ParentName = "itemdefinitiongroup"
                        Condition = frame.Condition
                        Location = frame.Location
                        Order = next ()
                    }
            | name, "itemgroup" ->
                let parts =
                    [ "include"; "exclude"; "remove"; "update" ]
                    |> List.map (fun part -> frame.Value part)

                addProperty frame ("@" + name) (String.Join("|", parts))
            | ("version" | "versionoverride" | "nowarn" | "includeassets" | "excludeassets" as name), parent when
                keptItems.Contains parent
                ->
                // An element comes after the attribute, so it wins.
                frame.Parent.Values[name] <- value
            | _ -> ()

        match readXml path text onEnd with
        | Some reason -> skipped reason
        | None when not isProject -> skipped "XML is not an MSBuild project; not scanned"
        | None ->
            { emptyScan with
                Contents =
                    MsBuild
                        {
                            Properties = List.ofSeq properties
                            Items = List.ofSeq items
                            Imports = List.ofSeq imports
                            Targets = List.ofSeq targets
                        }
            }

// ---- Solutions ----

/// Stands for every configuration, when a `.sln` does not say which projects it builds.
let internal everyConfiguration = "every configuration"

/// The projects in a `.sln` that it builds in some configuration.
let private readSln (path: string) (text: string) : SolutionProject list =
    let projects = List<string * string>()
    let built = Dictionary<string, List<string>> StringComparer.OrdinalIgnoreCase
    let listed = Dictionary<string, List<string>> StringComparer.OrdinalIgnoreCase

    let add (lists: Dictionary<string, List<string>>) (id: string) (configuration: string) =
        match lists.TryGetValue id with
        | true, known -> known.Add configuration
        | _ -> lists[id] <- List [ configuration ]

    let find (lists: Dictionary<string, List<string>>) (id: string) =
        match lists.TryGetValue id with
        | true, known -> List.ofSeq known
        | _ -> []

    // Those that the solution has; lines of projects for others have no effect.
    let declared = List<string>()
    let mutable inDeclarations = false
    let mutable inConfigurations = false
    let mutable hasConfigurations = false

    for line in text.Split '\n' do
        let line = line.Trim()

        if line.StartsWith("Project(", StringComparison.OrdinalIgnoreCase) then
            // Project("{type}") = "name", "path", "{id}"
            let parts = line.Split '"'

            // The type of a solution folder, which is not built whatever its path is.
            let isFolder =
                parts.Length > 1
                && parts[1].Contains("2150E333-8FDC-42A3-9474-1A3956D46DE8", StringComparison.OrdinalIgnoreCase)

            if parts.Length >= 8 && not isFolder then
                resolve (directoryOf path) parts[5]
                |> Option.iter (fun project -> projects.Add((project, parts[7].Trim())))
        elif line.StartsWith("GlobalSection(ProjectConfigurationPlatforms)", StringComparison.OrdinalIgnoreCase) then
            inConfigurations <- true
        elif line.StartsWith("GlobalSection(SolutionConfigurationPlatforms)", StringComparison.OrdinalIgnoreCase) then
            inDeclarations <- true
        elif line.StartsWith("EndGlobalSection", StringComparison.OrdinalIgnoreCase) then
            inConfigurations <- false
            inDeclarations <- false
        elif inDeclarations then
            let name = line.Split '='
            declared.Add(name[0].Trim().ToLowerInvariant())
        elif inConfigurations then
            hasConfigurations <- true

            // {id}.Debug|Any CPU.Build.0 = Debug|Any CPU
            let name = line.Split '='
            let name = name[0].Trim()
            let id = name.Substring(0, name.IndexOf '}' + 1)

            let configurationBefore (suffix: string) =
                if
                    name.Length > id.Length + suffix.Length
                    && name.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)
                then
                    Some(name.Substring(id.Length + 1, name.Length - id.Length - 1 - suffix.Length).ToLowerInvariant())
                else
                    None

            configurationBefore ".Build.0" |> Option.iter (add built id)
            configurationBefore ".ActiveCfg" |> Option.iter (add listed id)

    let isDeclared configuration =
        declared.Count = 0 || declared.Contains configuration

    let all =
        if declared.Count > 0 then
            List.ofSeq declared
        else
            Seq.concat (Seq.append built.Values listed.Values) |> Seq.distinct |> List.ofSeq

    [
        for project, id in projects do
            if not hasConfigurations then
                {
                    Path = project
                    Built = []
                    NotBuilt = [ everyConfiguration ]
                }
            else
                match find built id |> List.filter isDeclared with
                | [] -> ()
                | builtIn ->
                    {
                        Path = project
                        Built = builtIn
                        NotBuilt = List.except builtIn all
                    }
    ]

/// Reads a solution, `.sln` or `.slnx`.
let scanSolution: Scanner =
    fun path text ->
        if path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) then
            let projects = List<SolutionProject>()
            // For the project that is open: where it is not built. Projects are not nested.
            let notBuilt = List<string>()

            let onEnd (frame: Frame) =
                match frame.Name with
                | "build" when frame.ParentName = "project" ->
                    if not ((frame.Value "project").Trim().Equals("true", StringComparison.OrdinalIgnoreCase)) then
                        // Without a configuration, it holds for all of them.
                        match (frame.Value "solution").Trim().ToLowerInvariant() with
                        | ""
                        | "*"
                        | "*|*" -> notBuilt.Add "*"
                        | configuration -> notBuilt.Add configuration
                | "project" ->
                    if not (notBuilt.Contains "*") then
                        resolve (directoryOf path) (frame.Value "path")
                        |> Option.iter (fun project ->
                            projects.Add
                                {
                                    Path = project
                                    Built = []
                                    NotBuilt = List.ofSeq notBuilt
                                })

                    notBuilt.Clear()
                | _ -> ()

            match readXml path text onEnd with
            | Some reason -> skipped reason
            | None ->
                { emptyScan with
                    Contents = Solution(List.ofSeq projects)
                }
        else
            { emptyScan with
                Contents = Solution(readSln path text)
            }

// ---- File names ----

let private hasExtension (path: string) (extension: string) =
    path.EndsWith(extension, StringComparison.OrdinalIgnoreCase)

/// Whether a path is that of a solution.
let isSolution (path: string) : bool =
    hasExtension path ".sln" || hasExtension path ".slnx"

/// Whether a path is that of a file with MSBuild XML, going by its extension.
let isMsBuild (path: string) : bool =
    [ "proj"; ".props"; ".targets"; ".projitems"; "proj.user" ]
    |> List.exists (hasExtension path)

let private fileNameOf (path: string) =
    path.Substring(path.LastIndexOf '/' + 1).ToLowerInvariant()

/// Whether a path is that of a file with options that MSBuild reads by itself.
let isOptions (path: string) : bool =
    match fileNameOf path with
    | "directory.build.rsp"
    | "msbuild.rsp" -> true
    | _ -> false

/// Whether a path is that of a file that MSBuild imports into a solution, and not into projects.
let isForSolution (path: string) : bool =
    match fileNameOf path with
    | "directory.solution.props"
    | "directory.solution.targets" -> true
    | name ->
        (name.StartsWith("before.", StringComparison.Ordinal)
         || name.StartsWith("after.", StringComparison.Ordinal))
        && (name.EndsWith(".sln.targets", StringComparison.Ordinal)
            || name.EndsWith(".slnx.targets", StringComparison.Ordinal))

/// Whether a path is that of a filter for a solution.
let isFilter (path: string) : bool = hasExtension path ".slnf"

/// Whether a path is that of a file with settings for running tests.
let isRunSettings (path: string) : bool =
    hasExtension path ".runsettings"
    || hasExtension path "testconfig.json"
    || hasExtension path "xunit.runner.json"

let private jsonOptions =
    Json.JsonDocumentOptions(CommentHandling = Json.JsonCommentHandling.Skip, AllowTrailingCommas = true)

/// Reads a JSON document with `read`; a reason when it is not JSON.
let private readJson (text: string) (read: Json.JsonElement -> FileContents) : FileScan =
    try
        use document = Json.JsonDocument.Parse(text.TrimStart '\uFEFF', jsonOptions)

        { emptyScan with
            Contents = read document.RootElement
        }
    with :? Json.JsonException as ex ->
        skipped $"JSON could not be read; not scanned: {prefix 200 ex.Message}"

/// The value of a property, whatever the case of its name; the last one counts.
let private memberOf (name: string) (element: Json.JsonElement) : Json.JsonElement option =
    if element.ValueKind = Json.JsonValueKind.Object then
        element.EnumerateObject()
        |> Seq.filter (fun p -> p.Name.Equals(name, StringComparison.OrdinalIgnoreCase))
        |> Seq.tryLast
        |> Option.map _.Value
    else
        None

let private stringOf (element: Json.JsonElement) =
    if element.ValueKind = Json.JsonValueKind.String then
        Some(element.GetString())
    else
        None

/// The projects of a solution filter.
let scanFilter: Scanner =
    fun path text ->
        readJson text (fun root ->
            let solution = memberOf "solution" root

            let directory =
                solution
                |> Option.bind (memberOf "path")
                |> Option.bind stringOf
                |> Option.bind (resolve (directoryOf path))
                |> Option.map directoryOf
                |> Option.defaultValue (directoryOf path)

            Filter
                [
                    match solution |> Option.bind (memberOf "projects") with
                    | Some projects when projects.ValueKind = Json.JsonValueKind.Array ->
                        for project in projects.EnumerateArray() do
                            yield! stringOf project |> Option.bind (resolve directory) |> Option.toList
                    | _ -> ()
                ])

/// The settings in a `.runsettings`, `testconfig.json` or `xunit.runner.json`, by their path in lower case.
let scanRunSettings: Scanner =
    fun path text ->
        let found = Dictionary<string, List<string>>()

        let add (key: string) (value: string) =
            match found.TryGetValue key with
            | true, values -> values.Add value
            | _ -> found[key] <- List [ value ]

        let settings () =
            found
            |> Seq.map (fun s -> s.Key, String.Join("\001", s.Value))
            |> Map.ofSeq
            |> RunSettings

        if hasExtension path ".runsettings" then
            let onEnd (frame: Frame) =
                let rec pathOf (frame: Frame) =
                    if isNull frame || isNull frame.Parent then ""
                    elif isNull frame.Parent.Parent then frame.Name
                    else pathOf frame.Parent + "/" + frame.Name

                let key = pathOf frame

                for KeyValue(name, value) in frame.Values do
                    add $"{key}/@{name}" value

                match frame.Text.ToString().Trim() with
                | "" -> ()
                | value -> add key value

            match readXml path text onEnd with
            | Some reason -> skipped reason
            | None ->
                { emptyScan with
                    Contents = settings ()
                }
        else
            readJson text (fun root ->
                let rec visit (key: string) (element: Json.JsonElement) =
                    match element.ValueKind with
                    | Json.JsonValueKind.Object ->
                        for property in element.EnumerateObject() do
                            let name = property.Name.ToLowerInvariant()
                            visit (if key = "" then name else $"{key}/{name}") property.Value
                    | _ -> add key (Json.JsonSerializer.Serialize element)

                visit "" root
                settings ())

/// The options in a response file.
let scanOptions: Scanner =
    fun _ text ->
        { emptyScan with
            Contents =
                text.Split([| '\n'; '\r' |], StringSplitOptions.RemoveEmptyEntries ||| StringSplitOptions.TrimEntries)
                |> Array.filter (fun line -> not (line.StartsWith '#'))
                |> List.ofArray
                |> Options
        }

/// The parts of `global.json` that choose how `dotnet test` runs tests, and the versions of SDKs.
let scanGlobalJson: Scanner =
    fun _ text ->
        readJson text (fun root ->
            TestSettings(
                memberOf "test" root
                |> Option.map Json.JsonSerializer.Serialize
                |> Option.defaultValue "",
                Map.ofList
                    [
                        match memberOf "msbuild-sdks" root with
                        | Some sdks when sdks.ValueKind = Json.JsonValueKind.Object ->
                            for sdk in sdks.EnumerateObject() do
                                sdk.Name.ToLowerInvariant(), Json.JsonSerializer.Serialize sdk.Value
                        | _ -> ()
                    ]
            ))

/// Whether a path is that of a file that chooses how `dotnet test` runs tests.
let isGlobalJson (path: string) : bool = fileNameOf path = "global.json"

/// Whether a path is that of a project.
let isProject (path: string) : bool = hasExtension path "proj"

/// Whether what a file says is only about one project: it is the project, or its `.user` file.
let isLeaf (path: string) : bool =
    isProject path || hasExtension path "proj.user"
