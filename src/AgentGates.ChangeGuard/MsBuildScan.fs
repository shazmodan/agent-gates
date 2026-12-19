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
let private maxCondition = 200

/// Encodings in which everything that matters in a project file is written as in UTF-8. The text was
/// decoded as UTF-8; with another encoding, MSBuild could read something else.
let private isPlainEncoding (name: string) =
    let name = name.ToLowerInvariant()

    name = "utf-8"
    || name = "us-ascii"
    || name = "iso-8859-1"
    || name.StartsWith("windows-125", StringComparison.Ordinal)

let private boundCondition (condition: string) =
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

                    let frame = Frame(name, current, condition, location, attributes)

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
let private keptItems =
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
        let intern = interner ()
        let mutable isProject = false
        let mutable order = 0

        let next () =
            order <- order + 1
            order

        let addSdk (location: Location) (names: string) (version: string) =
            for sdk in splitList names do
                let slash = sdk.IndexOf '/'

                imports.Add
                    {
                        Project = ""
                        Sdk = if slash < 0 then sdk else sdk.Substring(0, slash)
                        SdkVersion = if slash < 0 then version else sdk.Substring(slash + 1)
                        Location = location
                        Order = next ()
                    }

        let onEnd (frame: Frame) =
            let value = frame.Text.ToString().Trim()

            match frame.Name, frame.ParentName with
            | "project", "" ->
                isProject <- true
                addSdk frame.Location (frame.Value "sdk") ""
            | "sdk", "project" -> addSdk frame.Location (frame.Value "name") (frame.Value "version")
            | "import", _ ->
                let project = frame.Value "project"

                if frame.Value "sdk" <> "" then
                    addSdk frame.Location (frame.Value "sdk") (frame.Value "version")
                elif project <> "" then
                    imports.Add
                        {
                            Project = project
                            Sdk = ""
                            SdkVersion = ""
                            Location = frame.Location
                            Order = next ()
                        }
            | name, "propertygroup" ->
                properties.Add
                    {
                        Name = intern name
                        Value = value
                        Condition = frame.Condition
                        Location = frame.Location
                        Order = next ()
                    }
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
                        IsDefinition = frame.ParentName = "itemdefinitiongroup"
                        Condition = frame.Condition
                        Location = frame.Location
                        Order = next ()
                    }
            | ("version" | "versionoverride" | "nowarn" as name), parent when keptItems.Contains parent ->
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
                        }
            }

// ---- Solutions ----

/// The projects in a `.sln` that it builds in some configuration.
let private readSln (path: string) (text: string) : string list =
    let projects = List<string * string>()
    let built = HashSet<string>()
    let mutable inConfigurations = false
    let mutable hasConfigurations = false

    for line in text.Split '\n' do
        let line = line.Trim()

        if line.StartsWith("Project(", StringComparison.OrdinalIgnoreCase) then
            // Project("{type}") = "name", "path", "{id}"
            let parts = line.Split '"'

            if parts.Length >= 8 then
                resolve (directoryOf path) parts[5]
                |> Option.iter (fun project -> projects.Add((project, parts[7].ToUpperInvariant())))
        elif line.StartsWith("GlobalSection(ProjectConfigurationPlatforms)", StringComparison.OrdinalIgnoreCase) then
            inConfigurations <- true
        elif line.StartsWith("EndGlobalSection", StringComparison.OrdinalIgnoreCase) then
            inConfigurations <- false
        elif inConfigurations then
            hasConfigurations <- true

            // {id}.Debug|Any CPU.Build.0 = Debug|Any CPU
            if line.Contains(".Build.0", StringComparison.OrdinalIgnoreCase) then
                built.Add(line.Substring(0, line.IndexOf '}' + 1).ToUpperInvariant()) |> ignore

    [
        for project, id in projects do
            if not hasConfigurations || built.Contains id then
                project
    ]

/// Reads a solution, `.sln` or `.slnx`.
let scanSolution: Scanner =
    fun path text ->
        if path.EndsWith(".slnx", StringComparison.OrdinalIgnoreCase) then
            let projects = List<string>()

            let onEnd (frame: Frame) =
                match frame.Name with
                | "build" when frame.ParentName = "project" ->
                    // Without a configuration, it holds for all of them.
                    if
                        frame.Value "solution" = ""
                        && frame.Value("project").Equals("false", StringComparison.OrdinalIgnoreCase)
                    then
                        frame.Parent.Values["isoff"] <- "true"
                | "project" when frame.Value "isoff" = "" ->
                    resolve (directoryOf path) (frame.Value "path") |> Option.iter projects.Add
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

/// Whether a path is that of a project, and not of a file that projects import.
let isLeaf (path: string) : bool =
    hasExtension path "proj" || hasExtension path "proj.user"
