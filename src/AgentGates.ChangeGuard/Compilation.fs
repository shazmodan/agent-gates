/// Which project compiles and runs a test file, going by the XML of project files and solutions. Nothing
/// is evaluated: an item or property counts whatever its condition is. Pure.
module AgentGates.ChangeGuard.Compilation

open System
open System.Collections.Generic
open System.Text.RegularExpressions
open AgentGates.Core.Findings
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.MsBuildScan
open AgentGates.ChangeGuard.TestRunners

/// The project files and solutions of one version of the repository.
type Version =
    {
        /// Everything that `isMsBuild` accepts, as git writes it.
        Files: string list
        /// The contents of one of `Files`. None when it has not been read.
        Read: string -> FileContents option
        /// The projects in the solutions that count. None when there are no such solutions.
        Solutions: HashSet<string> option
        /// Whether there is a file with this path, of any kind.
        Exists: string -> bool
        /// The same, when the case of names matters, as it does on Linux.
        ExistsExactly: string -> bool
        /// Whether the change touches a file, so that its contents are not those of the other version.
        IsChanged: string -> bool
        /// The versions of SDKs in `global.json`, by name in lower case.
        Sdks: Map<string, string>
        /// Most elements that are looked at for all projects together.
        MaxWork: int
    }

let private isExtension (path: string) (extensions: string list) =
    extensions
    |> List.exists (fun e -> path.EndsWith(e, StringComparison.OrdinalIgnoreCase))

let private isCSharp path = isExtension path [ ".cs" ]

/// Whether a path is that of a source file that the scanners read.
let isSource (path: string) : bool =
    isExtension path [ ".cs"; ".fs"; ".fsi"; ".fsx" ]

/// The directories above a path, from the top: "", "a/", "a/b/".
let directoriesAbove (path: string) : string list =
    [
        ""
        for i in 0 .. path.Length - 1 do
            if path[i] = '/' then
                path.Substring(0, i + 1)
    ]

// ---- What a project consists of ----

/// What a property is looked at for, found out once for each file.
[<Struct>]
type private Use = { IsSetting: bool; IsDecisive: bool }

type private Element =
    | Property of MsBuildProperty * Use
    | Item of MsBuildItem
    | Import of MsBuildImport
    | Target of MsBuildTarget

let private elementsOf (scan: ProjectScan) : Element list =
    [
        for p in scan.Properties ->
            let isSetting =
                interpreted.Contains p.Name
                || p.Name = "targetframework"
                || p.Name = "targetframeworks"
                || p.Name = "defineconstants"
                || isNeeded p.Name

            p.Order,
            Property(
                p,
                {
                    IsSetting = isSetting
                    IsDecisive = isDecisive p.Name p.Value
                }
            )
        for i in scan.Items -> i.Order, Item i
        for i in scan.Imports -> i.Order, Import i
        for t in scan.Targets -> t.Order, Target t
    ]
    |> List.sortBy fst
    |> List.map snd

/// The files with this name that MSBuild applies to a project in a directory: the nearest one, and those
/// that it imports in turn. `read` gives the contents of the files that exist.
let governing (read: string -> FileContents option) (name: string) (directory: string) : string list =
    let nearest directory =
        directoriesAbove directory
        |> List.rev
        |> List.map (fun above -> above + name)
        |> List.tryFind (read >> Option.isSome)

    let above (directory: string) =
        match directory.TrimEnd('/').LastIndexOf '/' with
        | _ when directory = "" -> None
        | i -> nearest (directory.Substring(0, i + 1))

    let rec follow (found: string list) (path: string) =
        if List.contains path found || found.Length > 50 then
            found
        else
            let found = path :: found

            match read path with
            | Some(MsBuild scan) ->
                scan.Imports
                |> List.choose (fun i ->
                    if i.Project.Contains("OfFileAbove", StringComparison.OrdinalIgnoreCase) then
                        above (directoryOf path)
                    else
                        i.Project.Replace("$(MSBuildThisFileDirectory)", "", StringComparison.OrdinalIgnoreCase)
                        |> unescape
                        |> resolve (directoryOf path)
                        |> Option.filter (fun p ->
                            p.Substring(p.LastIndexOf '/' + 1).Equals(name, StringComparison.OrdinalIgnoreCase)
                            && (read p).IsSome))
                |> List.fold follow found
            | _ -> found

    nearest directory |> Option.map (follow []) |> Option.defaultValue []

/// Something that may keep tests from running.
type Doubt =
    {
        /// Equal in both versions when nothing about it changed. Has everything that the text depends on.
        Key: string
        /// For the message: "removes files by a name that is computed".
        Text: string
    }

/// Where a file belongs in one version.
type Membership =
    {
        Home: Home
        /// The project that compiles it, or that should; "" when there is none.
        Project: string
        /// The condition under which it is compiled; "" when it always is.
        Condition: string
        /// Why it does not run; "" when it does.
        Reason: string
        /// Why it may not be compiled, although the project is in order.
        Doubts: Doubt list
    }

    /// Whether the project file tells that the file is compiled, or that it is not.
    member this.IsCertain = this.Doubts.IsEmpty

let private nowhere =
    {
        Home = NoProject
        Project = ""
        Condition = ""
        Reason = "it is not below a project"
        Doubts = []
    }

/// How sure it is that a project has something.
type internal Presence =
    | Absent = 0
    | Perhaps = 1
    | Present = 2

/// The symbols for `#if` with which a project is compiled for one framework.
type internal Framework =
    {
        /// As written, or `?` and a key when it is computed.
        Name: string
        Symbols: Set<string>
    }

/// What the files that apply to a project say about its tests.
type internal Evaluation =
    {
        Files: HashSet<string>
        Doubts: Doubt list
        /// Like doubts, but less likely to matter.
        Remarks: Doubt list
        /// The values of properties without which tests may not run. None for one that is not certain,
        /// with everything that it depends on.
        Needed: Map<string, string option * string>
        /// The packages, projects, SDKs and files that it refers to, with whether they can be used and
        /// everything that this depends on.
        Packages: Map<string, Presence * string>
        /// The paths of imports that were not found, as far as they are known.
        Unresolved: string list
        IsExecutable: Presence
        IsSwitchedOff: bool
        IsInSolution: bool
        Frameworks: Framework list
        /// Symbols that are only defined under a condition, with everything that this depends on.
        ConditionalSymbols: Map<string, string>
        /// Symbols in other properties.
        OtherSymbols: string
        Compiles: string -> Membership
    }

/// Deepest chain of imports that is followed.
let private maxImports = 10

/// Most target frameworks of a project that are looked at.
let private maxFrameworks = 100

/// Most combinations of symbols that are tried for all conditions of a change together.
let private maxCombinations = 2_000_000

/// Most patterns that are tried for a project.
let private maxPatterns = 200

/// Longest value of a property that is worked out.
let private maxValue = 2_000

let private reference =
    Regex(@"\$\(\s*([A-Za-z_][A-Za-z0-9_-]*)", RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant)

let private itemReference =
    Regex(@"@\(\s*([A-Za-z_][A-Za-z0-9_.-]*)", RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant)

let private plainReference =
    Regex(@"\$\(([A-Za-z_][A-Za-z0-9_-]*)\)", RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant)

/// `$([MSBuild]::GetPathOfFileAbove('name', 'directory'))`, after the directory is known.
let private pathAbove =
    Regex(
        @"\$\(\[MSBuild\]::GetPathOfFileAbove\(\s*['""]?([^'""(),$]+)['""]?\s*(?:,\s*['""]?([^'""(),$]*)['""]?\s*)?\)\)",
        RegexOptions.NonBacktracking
        ||| RegexOptions.CultureInvariant
        ||| RegexOptions.IgnoreCase
    )

/// `$([MSBuild]::GetDirectoryNameOfFileAbove(directory, 'name'))`.
let private directoryAbove =
    Regex(
        @"\$\(\[MSBuild\]::GetDirectoryNameOfFileAbove\(\s*['""]?([^'""(),$]+)['""]?\s*,\s*['""]?([^'""(),$]+)['""]?\s*\)\)",
        RegexOptions.NonBacktracking
        ||| RegexOptions.CultureInvariant
        ||| RegexOptions.IgnoreCase
    )

/// Starts a path from the top of the repository.
let private topMark = "\000"

let private isUnknown (text: string) =
    text.Contains "$(" || text.Contains "@(" || text.Contains "%("

let private isPattern (spec: string) = spec.Contains '*' || spec.Contains '?'

let private fileName (path: string) =
    path.Substring(path.LastIndexOf '/' + 1)

/// A path with wildcards or without, from the top of the repository. None when it is not known which files
/// of the repository it means: it is absolute, leads out of the repository (and perhaps back), goes up from
/// a wildcard, or has `**` as a part of a name.
let private locate (directory: string) (text: string) : string option =
    let path =
        if text.StartsWith(topMark, StringComparison.Ordinal) then
            Some("", text.Substring(1).TrimStart('/', '\\'))
        elif text.Contains topMark then
            None
        else
            Some(directory, text)

    let isOdd (path: string) =
        let segments = path.Replace('\\', '/').Split '/'
        let first = segments |> Array.tryFindIndex isPattern

        (match first with
         | Some i -> segments |> Array.skip i |> Array.contains ".."
         | None -> false)
        || segments |> Array.exists (fun s -> s <> "**" && s.Contains "**")

    match path with
    | Some(directory, path) when not (isOdd path) -> resolve directory path
    | _ -> None

/// A directory from the top of the repository, "" or with '/' at the end. None when it is outside.
let private locateDirectory (text: string) : string option =
    // With a name below it, because the top is not a path.
    locate "" (text + "/x") |> Option.map directoryOf

/// A pattern as a regular expression. None when it is too long to be matched safely.
let private toRegex (pattern: string) : Regex option =
    if pattern.Length > 500 then
        None
    else
        let segments = pattern.Split '/'

        let text =
            segments
            |> Array.mapi (fun i segment ->
                let isLast = i = segments.Length - 1

                match segment with
                | "**" when isLast -> ".*"
                | "**" -> "(?:[^/]+/)*"
                | _ ->
                    Regex.Escape(segment).Replace(@"\*", "[^/]*").Replace(@"\?", "[^/]")
                    + (if isLast then "" else "/"))
            |> String.concat ""

        Some(
            Regex(
                $@"\A{text}\z",
                RegexOptions.NonBacktracking
                ||| RegexOptions.IgnoreCase
                ||| RegexOptions.CultureInvariant
            )
        )

let private hash (text: string) =
    Text.Encoding.UTF8.GetBytes text
    |> Security.Cryptography.SHA256.HashData
    |> Convert.ToHexString

let private show (text: string) =
    Scanning.truncate Scanning.maxExcerpt text

/// `outer` and `inner`, when both must hold.
let private both (outer: string) (inner: string) =
    match outer, inner with
    | "", condition
    | condition, "" -> condition
    | _ when outer = inner -> outer
    | _ -> boundCondition $"{outer} and {inner}"

/// The parts of a package that a runner needs. Without them, the package does nothing.
let private hasAssets (includes: string) (excludes: string) =
    let parts (text: string) =
        (splitList text) |> List.map (fun p -> p.ToLowerInvariant()) |> set

    let includes, excludes = parts includes, parts excludes
    let needed = [ "build"; "compile"; "runtime" ]

    (includes.IsEmpty
     || includes.Contains "all"
     // The usual ones for a runner, which is not compiled against.
     || (includes.Contains "build" && includes.Contains "runtime"))
    && not (excludes.Contains "all")
    && not (List.exists excludes.Contains needed)
    && not (Seq.exists isUnknown (Seq.append includes excludes))

let private nameMethod =
    Regex(
        @"\$\(MSBuildProjectName\.(EndsWith|StartsWith|Contains)\(\s*['""`]([^'""`()]*)['""`]\s*\)\)",
        RegexOptions.NonBacktracking
        ||| RegexOptions.CultureInvariant
        ||| RegexOptions.IgnoreCase
    )

let private nameComparison =
    Regex(
        @"'\$\(MSBuildProjectName\)'\s*[!=]=\s*'([^'$@%]*)'",
        RegexOptions.NonBacktracking
        ||| RegexOptions.CultureInvariant
        ||| RegexOptions.IgnoreCase
    )

let private aboutProject =
    Regex(
        @"\$\(\s*MSBuildProject(Name|File|FullPath|Directory)",
        RegexOptions.NonBacktracking
        ||| RegexOptions.CultureInvariant
        ||| RegexOptions.IgnoreCase
    )

let private frameworkComparison =
    Regex(
        @"'\$\(TargetFramework\)'\s*(==|!=)\s*'([^'$@%]*)'",
        RegexOptions.NonBacktracking
        ||| RegexOptions.CultureInvariant
        ||| RegexOptions.IgnoreCase
    )

let private existence =
    Regex(
        @"Exists\(\s*['""`]([^'""`]*)['""`]\s*\)",
        RegexOptions.NonBacktracking
        ||| RegexOptions.CultureInvariant
        ||| RegexOptions.IgnoreCase
    )

/// The answers to what a text asks about the name of the project; the project itself when it asks something
/// else. So a new name only makes a difference when an answer is another one.
let private answersAbout (project: string) (text: string) : string list =
    if not (aboutProject.IsMatch text) then
        []
    else
        let file = project.Substring(project.LastIndexOf '/' + 1)
        let name = file.Substring(0, max 0 (file.LastIndexOf '.'))

        [
            for m in nameMethod.Matches text do
                let part = m.Groups[2].Value

                match m.Groups[1].Value.ToLowerInvariant() with
                | "endswith" -> name.EndsWith(part, StringComparison.Ordinal)
                | "startswith" -> name.StartsWith(part, StringComparison.Ordinal)
                | _ -> name.Contains(part, StringComparison.Ordinal)
                |> string

            for m in nameComparison.Matches text do
                string (name.Equals(m.Groups[1].Value, StringComparison.OrdinalIgnoreCase))

            let rest = nameComparison.Replace(nameMethod.Replace(text, ""), "")

            if aboutProject.IsMatch rest then
                project
        ]

/// The symbols that the SDK defines for a framework.
let private symbolsOf (framework: string) : Set<string> =
    let name, platform =
        match framework.IndexOf '-' with
        | -1 -> framework, ""
        | i -> framework.Substring(0, i), framework.Substring(i + 1)

    let symbol (name: string) =
        name.Replace('.', '_').Replace('-', '_').ToUpperInvariant()

    /// All versions up to this one, with the same start.
    let orGreater (start: string) (versions: string list) (last: string) =
        match List.tryFindIndex ((=) last) versions with
        | Some i ->
            versions
            |> List.truncate (i + 1)
            |> List.map (fun version -> symbol $"{start}{version}_or_greater")
        | None -> []

    let core = [ "1.0"; "1.1"; "2.0"; "2.1"; "2.2"; "3.0"; "3.1" ]

    let full =
        [
            "20"
            "35"
            "40"
            "45"
            "451"
            "452"
            "46"
            "461"
            "462"
            "47"
            "471"
            "472"
            "48"
            "481"
        ]

    let standard = [ "1.0"; "1.1"; "1.2"; "1.3"; "1.4"; "1.5"; "1.6"; "2.0"; "2.1" ]

    let platform = platform.TrimEnd(Array.append [| '.' |] [| '0' .. '9' |])

    set
        [
            if name <> "" && not (isUnknown name) then
                symbol name

            if platform <> "" then
                symbol platform

            if name.StartsWith("netcoreapp", StringComparison.Ordinal) then
                "NETCOREAPP"
                yield! orGreater "netcoreapp" core (name.Substring 10)
            elif name.StartsWith("netstandard", StringComparison.Ordinal) then
                "NETSTANDARD"
                yield! orGreater "netstandard" standard (name.Substring 11)
            elif name.StartsWith("net", StringComparison.Ordinal) && name.Contains '.' then
                "NET"
                "NETCOREAPP"
                yield! orGreater "netcoreapp" core "3.1"

                match Int32.TryParse(name.Substring(3, name.IndexOf '.' - 3)) with
                | true, major when major < 100 ->
                    for version in 5..major do
                        $"NET{version}_0_OR_GREATER"
                | _ -> ()
            elif name.StartsWith("net", StringComparison.Ordinal) then
                "NETFRAMEWORK"
                yield! orGreater "net" full (name.Substring 3)
        ]

/// Answers questions about one version. Keeps what it worked out, so make a new one when more files have
/// been read.
type Projects(version: Version, isLenient: string -> bool) =
    let actual = Dictionary<string, string> StringComparer.OrdinalIgnoreCase

    do
        for file in version.Files do
            actual.TryAdd(file, file) |> ignore

    let elements = Dictionary<string, Element array>()
    let unread = HashSet<string>()
    let mutable work = 0

    let find (path: string) =
        match actual.TryGetValue path with
        | true, file -> Some file
        | _ -> None

    let read (file: string) : Element array =
        match elements.TryGetValue file with
        | true, known -> known
        | _ ->
            match version.Read file with
            | None ->
                unread.Add file |> ignore
                [||]
            | Some(MsBuild scan) ->
                let found = Array.ofList (elementsOf scan)
                elements[file] <- found
                found
            | Some _ -> [||]

    /// The file with this name in a directory or above it.
    let findAbove (name: string) (directory: string) =
        directoriesAbove directory
        |> List.rev
        |> List.tryPick (fun above -> find (above + name))

    /// Files such as `obj/A.csproj.x.props`, which the SDK imports into the project with that name. The
    /// directory can be changed, so a file of that kind counts wherever it is.
    let extensions =
        lazy
            (let found = Dictionary<string, List<string>> StringComparer.OrdinalIgnoreCase

             for file in version.Files do
                 let name = fileName file

                 match name.IndexOf("proj.", StringComparison.OrdinalIgnoreCase) with
                 | -1 -> ()
                 | i when isExtension name [ ".props"; ".targets" ] ->
                     let project = name.Substring(0, i + 4)

                     match found.TryGetValue project with
                     | true, files -> files.Add file
                     | _ -> found[project] <- List [ file ]
                 | _ -> ()

             found)

    let extensionsOf (project: string) (extension: string) =
        match extensions.Value.TryGetValue(fileName project) with
        | true, files ->
            files
            |> Seq.filter (fun f -> isExtension f [ extension ])
            |> Seq.sort
            |> List.ofSeq
        | _ -> []

    let byDirectory =
        lazy
            (version.Files
             |> List.filter (fun file -> file.EndsWith("proj", StringComparison.OrdinalIgnoreCase))
             |> List.groupBy directoryOf
             |> dict)

    let evaluations = Dictionary<string, Evaluation>()

    /// The files that projects include although they are elsewhere, by project.
    let outside = Dictionary<string, HashSet<string>> StringComparer.OrdinalIgnoreCase
    let outsidePatterns = List<struct (string * Regex)>()

    /// The projects that include a file from another directory.
    let includers (path: string) : string list =
        [
            match outside.TryGetValue path with
            | true, projects -> yield! projects
            | _ -> ()

            for struct (project, regex) in outsidePatterns do
                if regex.IsMatch path then
                    project
        ]
        |> List.distinct

    /// Puts in the properties whose values are known. A path that starts with a directory of the repository
    /// is written from its top, after `topMark`.
    let substitute (known: Dictionary<string, string option>) (file: string) (project: string) (text: string) =
        if not (text.Contains "$(") then
            text
        else
            let withoutExtension (name: string) =
                match name.LastIndexOf '.' with
                | -1 -> name
                | dot -> name.Substring(0, dot)

            let value (m: Match) =
                let name = m.Groups[1].Value.ToLowerInvariant()

                match name with
                | "msbuildthisfiledirectory" -> topMark + directoryOf file
                | "msbuildthisfile" -> fileName file
                | "msbuildthisfilename" -> withoutExtension (fileName file)
                | "msbuildthisfilefullpath" -> topMark + file
                | "msbuildprojectdirectory"
                | "projectdir" -> topMark + directoryOf project
                | "msbuildprojectfile" -> fileName project
                | "msbuildprojectname" -> withoutExtension (fileName project)
                | "msbuildprojectfullpath" -> topMark + project
                | _ ->
                    match known.TryGetValue name with
                    | true, Some value -> value
                    | _ -> m.Value

            let text = plainReference.Replace(text, value)

            if
                text.Length > maxValue
                || not (text.Contains("OfFileAbove", StringComparison.OrdinalIgnoreCase))
            then
                text
            else
                let above (name: string) (directory: string) =
                    match locateDirectory directory with
                    | Some directory -> findAbove (name.Trim()) directory
                    | None -> None

                let text =
                    pathAbove.Replace(
                        text,
                        fun (m: Match) ->
                            let directory =
                                if m.Groups[2].Success then
                                    m.Groups[2].Value
                                else
                                    topMark + directoryOf file

                            match above m.Groups[1].Value directory with
                            | Some path -> topMark + path
                            | None -> ""
                    )

                directoryAbove.Replace(
                    text,
                    fun (m: Match) ->
                        match above m.Groups[2].Value m.Groups[1].Value with
                        | Some path -> topMark + directoryOf path
                        | None -> ""
                )

    /// Works out everything about a project. Only `Files` is complete while files are still unread.
    let evaluate (project: string) : Evaluation =
        let files = HashSet<string>()
        let directory = directoryOf project
        // Every value that properties get, as written, and the values that are certain so far.
        let assigned = Dictionary<string, List<string>>()
        let known = Dictionary<string, string option>()
        /// For the paths in `Exists`, as written: whether there is such a file.
        let exists = Dictionary<string, string>()
        let mutable frameworks: string list = []
        let mutable isTooMuch = false

        let spend (amount: int) =
            work <- work + amount

            if work > version.MaxWork then
                isTooMuch <- true

        /// A text with the values of all properties and items that it depends on.
        let closure (text: string) =
            let sb = Text.StringBuilder(text)
            let seen = HashSet<string>()
            let waiting = Queue [ text ]

            while waiting.Count > 0 && not isTooMuch do
                let text = waiting.Dequeue()
                spend (1 + text.Length / 100)

                // What depends on the name of the project can change when it is renamed.
                for answer in answersAbout project text do
                    sb.Append('\002').Append answer |> ignore

                for m in existence.Matches text do
                    match exists.TryGetValue m.Groups[1].Value with
                    | true, answer -> sb.Append('\003').Append answer |> ignore
                    | _ -> ()

                // So that another framework only matters when it changes an answer.
                for m in frameworkComparison.Matches text do
                    let isNamed (framework: string) =
                        framework.Equals(m.Groups[2].Value, StringComparison.OrdinalIgnoreCase)

                    let answer =
                        if m.Groups[1].Value = "==" then
                            List.exists isNamed frameworks
                        else
                            List.exists (isNamed >> not) frameworks

                    sb.Append('\004').Append answer |> ignore

                let text = frameworkComparison.Replace(text, "")

                let names =
                    Seq.append
                        (reference.Matches text
                         |> Seq.map (fun m -> m.Groups[1].Value.ToLowerInvariant()))
                        (if text.Contains "@(" then
                             itemReference.Matches text
                             |> Seq.map (fun m -> "@" + m.Groups[1].Value.ToLowerInvariant())
                         else
                             Seq.empty)

                for name in names do
                    if seen.Add name then
                        match assigned.TryGetValue name with
                        | true, values ->
                            sb.Append('\n').Append(name) |> ignore

                            for value in values do
                                sb.Append('\001').Append value |> ignore
                                waiting.Enqueue value
                        | _ -> ()

            if sb.Length <= 200 then
                sb.ToString()
            else
                hash (sb.ToString())

        let doubts = List<struct (string * string)>()
        let doubt (key: string) (text: string) = doubts.Add(struct (key, text))

        let remarks = List<Doubt>()
        let targets = List<MsBuildTarget>()
        let unresolvedPaths = List<string>()
        let switches = Dictionary<string, List<string>>()
        // The values of the interpreted properties: condition, value.
        let settings = Dictionary<string, List<struct (string * string)>>()
        let items = List<struct (string * string * MsBuildItem)>()
        let excluded = List<struct (string * string * string)>()
        let packages = Dictionary<string, Presence>()
        let packageTexts = Dictionary<string, List<string>>()
        let mutable hasSdk = false

        let addTo (lists: Dictionary<string, List<'T>>) (key: string) (item: 'T) =
            match lists.TryGetValue key with
            | true, known -> known.Add item
            | _ -> lists[key] <- List [ item ]

        /// Finds out about the files that a condition asks for.
        let learn file (condition: string) =
            if
                condition <> ""
                && condition.Contains("Exists", StringComparison.OrdinalIgnoreCase)
            then
                for m in existence.Matches condition do
                    let path = m.Groups[1].Value
                    let text = unescape (substitute known file project path)

                    let answer =
                        if isUnknown text then
                            text
                        else
                            match locate (directoryOf file) text with
                            | Some path -> $"{version.Exists path} {version.ExistsExactly path}"
                            | None -> "?"

                    exists[path] <-
                        match exists.TryGetValue path with
                        | true, other when other <> answer -> $"{other} {answer}"
                        | _ -> answer

        let onProperty file condition (p: MsBuildProperty) (isUsed: Use) =
            let condition = both condition p.Condition

            let written =
                if condition = "" then
                    p.Value
                else
                    $"{p.Value} if {condition}"

            addTo assigned p.Name written

            let value =
                if condition <> "" || p.Name.StartsWith '@' then
                    None
                else
                    match substitute known file project p.Value with
                    | value when isUnknown value || value.Length > maxValue -> None
                    | value -> Some value

            known[p.Name] <- value

            if isUsed.IsSetting then
                addTo settings p.Name (struct (condition, Option.defaultValue p.Value value))

            if p.Name.StartsWith("defaultitemexcludes", StringComparison.Ordinal) then
                excluded.Add(struct (file, condition, p.Value))
            elif isUsed.IsDecisive then
                addTo switches p.Name written

        /// Whether a condition only asks for a file that is there; then it always holds.
        let isExistence file (condition: string) (path: string) =
            condition <> ""
            && substitute known file project condition = $"Exists('{substitute known file project path}')"

        let rec visit depth condition (file: string) =
            if not isTooMuch && files.Add file then
                let contents = read file
                spend contents.Length

                if not isTooMuch then
                    for element in contents do
                        match element with
                        | Property(p, isUsed) ->
                            learn file p.Condition
                            onProperty file condition p isUsed
                        | Item i ->
                            learn file i.Condition
                            items.Add(struct (file, condition, i))
                        | Target t -> targets.Add t
                        | Import i when i.Project <> "" ->
                            learn file i.Condition
                            import depth (both condition i.Condition) file i
                        | Import i ->
                            hasSdk <- hasSdk || file = project
                            let sdk = i.Sdk.ToLowerInvariant()
                            let condition = both condition i.Condition

                            addTo packageTexts ("sdk " + sdk) condition

                            if not (packages.ContainsKey("sdk " + sdk)) || condition = "" then
                                packages["sdk " + sdk] <-
                                    if condition = "" then
                                        Presence.Present
                                    else
                                        Presence.Perhaps

                            if not (knownSdks.Contains sdk) then
                                // What it does can change with its version.
                                let version =
                                    if i.SdkVersion <> "" then
                                        i.SdkVersion
                                    else
                                        version.Sdks.TryFind sdk |> Option.defaultValue ""

                                doubt $"sdk {sdk} {version} {condition}" $"uses the SDK {show i.Sdk}"

        and import depth condition file i =
            for spec in splitList i.Project do
                let text = unescape (substitute known file project spec)

                let unresolvedFor key why =
                    let text = $"imports {show spec}, which {why}"
                    addTo packageTexts $"import {spec}" ""
                    packages[$"import {spec}"] <- Presence.Present
                    unresolvedPaths.Add spec
                    doubt ($"import {why} {key}" + closure $"{spec} if {condition}") text

                let unresolved = unresolvedFor ""

                /// A file that is not there. Files that only exist on some machines are imported like this.
                let missing () =
                    if isExistence file i.Condition i.Project then
                        remarks.Add
                            {
                                Key = "import " + closure $"{spec} if {condition}"
                                Text = $"imports {show spec} when it is there, and it is not in the repository"
                            }
                    else
                        unresolved "is not in the repository"

                let follow condition path =
                    if depth >= maxImports then
                        unresolved "is nested too deeply"
                    else
                        visit (depth + 1) condition path

                if text.Trim() = "" then
                    // No file was found above.
                    ()
                elif isUnknown text then
                    unresolved "is a computed path"
                else
                    match locate (directoryOf file) text with
                    | None -> missing ()
                    | Some path when isPattern path ->
                        match toRegex path with
                        | Some regex ->
                            spend version.Files.Length

                            for found in version.Files |> List.filter regex.IsMatch |> List.sort do
                                follow condition found
                        | None -> unresolved "is too long"
                    | Some path ->
                        match find path with
                        | Some found ->
                            let condition =
                                if isExistence file i.Condition i.Project && condition = i.Condition then
                                    ""
                                else
                                    condition

                            follow condition found
                        | None when version.Exists path ->
                            files.Add path |> ignore
                            unresolvedFor (if version.IsChanged path then "now " else "") "is not read"
                        | None -> missing ()

        /// Follows a file that MSBuild finds by its name.
        let visitNearest (name: string) =
            match findAbove name directory with
            | Some found ->
                // Whether it is found with other letters depends on the system.
                if not (found.EndsWith(name, StringComparison.Ordinal)) then
                    doubt $"case {found}" $"uses {show found}, which is only found where case does not matter"

                visit 0 "" found
            | None -> ()

        // The order in which MSBuild reads them.
        visitNearest "Directory.Build.props"
        extensionsOf project ".props" |> List.iter (visit 0 "")
        visitNearest "Directory.Packages.props"
        visit 0 "" project
        find (project + ".user") |> Option.iter (visit 0 "")
        extensionsOf project ".targets" |> List.iter (visit 0 "")
        visitNearest "Directory.Build.targets"

        // ---- Properties that are interpreted ----

        /// The value that a property has in the end. None when it depends on a condition or is computed.
        let settled (name: string) (initial: string) : string option =
            match settings.TryGetValue name with
            | false, _ -> Some initial
            | true, values ->
                (Some initial, values)
                ||> Seq.fold (fun state (struct (condition, value)) ->
                    let value = (unescape value).Trim().ToLowerInvariant()

                    if isUnknown value then None
                    elif condition = "" || state = Some value then Some value
                    else None)

        let written (name: string) =
            match assigned.TryGetValue name with
            | true, values -> closure (String.Join("\001", values))
            | _ -> ""

        /// Whether a switch is on. When that is not known, it is a doubt.
        let isOn name (isInitially: bool) =
            match settled name (if isInitially then "true" else "false") with
            | Some "" when name = "istestproject" ->
                // The test SDK sets it before or after the project, depending on its version.
                doubt $"{name} {written name}" $"sets {name} to nothing"
                true
            | Some "" -> isInitially
            | Some value -> value = "true"
            | None ->
                doubt $"{name} {written name}" $"sets {name} in a way that depends on something else"
                true

        let isSwitchedOff = not (isOn "istestproject" true)

        let isExecutable =
            match settled "outputtype" "library" with
            | Some "exe"
            | Some "winexe" -> Presence.Present
            | Some _ -> Presence.Absent
            | None -> Presence.Perhaps

        /// Puts values together: one without a condition replaces those before, unless it has them in it.
        let collected (name: string) : struct (string * string) list =
            match settings.TryGetValue name with
            | true, values ->
                ([], values)
                ||> Seq.fold (fun state (struct (condition, value) as next) ->
                    let keeps = value.Contains($"$({name})", StringComparison.OrdinalIgnoreCase)

                    if condition = "" && not keeps then
                        [ next ]
                    else
                        next :: state)
                |> List.rev
            | _ -> []

        frameworks <-
            (let several = collected "targetframeworks"
             let isSet = several |> List.exists (fun (struct (_, value)) -> value.Trim() <> "")

             (if isSet then several else collected "targetframework")
             |> List.collect (fun (struct (_, value)) -> splitList (value.ToLowerInvariant()))
             |> List.filter (fun name -> name <> "$(targetframeworks)" && name <> "$(targetframework)")
             |> List.distinct)

        if frameworks.Length > maxFrameworks then
            doubt (closure $"frameworks {String.Join(';', frameworks)}") "targets too many frameworks to look at"
            frameworks <- List.truncate maxFrameworks frameworks

        for target in frameworks do
            if target.StartsWith("netstandard", StringComparison.Ordinal) then
                doubt $"framework {target}" $"targets {show target}, for which no tests are run"

        for target in
            actingTargets
                (List.ofSeq targets)
                (seq {
                    for KeyValue(name, values) in assigned do
                        for value in values do
                            name, value
                }) do
            let hooks = String.Join(';', target.Hooks)

            doubt
                (closure $"target {target.Name} {hooks} {target.Text} if {target.Condition}")
                $"has the target {show target.Name}, which can change what is compiled or run"

        for KeyValue(name, values) in switches do
            doubt $"{name} {closure (String.Join('\001', values))}" $"sets {name} to {show values[values.Count - 1]}"

        // ---- Packages ----

        for struct (file, outer, i) in items do
            if i.Kind = "packagereference" || i.Kind = "globalpackagereference" then
                let condition = both outer i.Condition
                let isUsable = hasAssets i.IncludeAssets i.ExcludeAssets

                let names (specs: string) =
                    splitList specs
                    |> List.map (fun spec ->
                        let name = unescape (substitute known file project spec)
                        name.Trim().ToLowerInvariant())

                let describe =
                    $"{i.Include}|{i.Exclude}|{i.Update}|{i.Remove}|{i.IncludeAssets}|{i.ExcludeAssets}|{condition}"

                /// Changes what is known about the packages that a name means.
                let change (name: string) (presence: Presence) =
                    let matching =
                        if isUnknown name || isPattern name then
                            spend packages.Count
                            List.ofSeq packages.Keys
                        else
                            [ name ]

                    for id in matching do
                        if packages.ContainsKey id && not (id.Contains ' ') then
                            packages[id] <- min packages[id] presence
                            addTo packageTexts id describe

                if i.IsDefinition then
                    if not isUsable then
                        doubt $"assets {describe}" "leaves out parts of every package"
                else
                    for name in names i.Include do
                        if i.Exclude <> "" then
                            // What is left is not worked out.
                            doubt ("package " + closure describe) $"refers to {show name} with an Exclude"
                        elif isUnknown name then
                            doubt ("package " + closure describe) $"refers to packages by the computed name {show name}"
                        elif i.Kind = "globalpackagereference" && not isUsable then
                            // The project can refer to it too, with other assets.
                            if bringsTests name then
                                doubt
                                    ("package " + closure describe)
                                    $"leaves out parts of {show name} for every project"
                        else
                            let now =
                                if not isUsable then Presence.Absent
                                elif condition <> "" then Presence.Perhaps
                                else Presence.Present

                            // Which of two references counts depends on the version of NuGet.
                            packages[name] <-
                                match packages.TryGetValue name with
                                | true, before when before <> now -> Presence.Perhaps
                                | _ -> now

                            addTo packageTexts name describe

                    for name in names i.Remove do
                        // A pattern does not mean names for packages, but it looks as if.
                        change
                            name
                            (if condition <> "" || isPattern name then
                                 Presence.Perhaps
                             else
                                 Presence.Absent)

                    if not isUsable then
                        for name in names i.Update do
                            change name (if condition = "" then Presence.Absent else Presence.Perhaps)

            elif i.Kind = "projectreference" && not i.IsDefinition then
                let condition = both outer i.Condition

                for spec in splitList i.Include do
                    let text = unescape (substitute known file project spec)

                    let path =
                        (if isUnknown text then None else locate directory text)
                        |> Option.defaultValue spec

                    let key = "project " + path.ToLowerInvariant()

                    packages[key] <-
                        if condition = "" then
                            Presence.Present
                        else
                            Presence.Perhaps

                    addTo packageTexts key condition

        // ---- Source files ----

        let exact = Dictionary<string, List<int>> StringComparer.OrdinalIgnoreCase
        let patterns = List<struct (int * Regex)>()
        let operations = List<struct (bool * string * (string -> bool))>()
        let conditionKeys = Dictionary<string, string>()
        // Names of files that are not known: the text, and everything that it depends on.
        let unknownIncludes = List<struct (string * string)>()
        let unknownRemoves = List<struct (string * string)>()
        let mutable patternCount = 0
        let mutable hasInclude = false

        let patternOf (path: string) =
            patternCount <- patternCount + 1
            if patternCount > maxPatterns then None else toRegex path

        let isDefaultExcludes (spec: string) =
            spec.StartsWith("$(DefaultItemExcludes", StringComparison.OrdinalIgnoreCase)
            || spec.StartsWith("$(DefaultExcludesInProjectFolder", StringComparison.OrdinalIgnoreCase)

        /// What a list of paths matches, for `Exclude`.
        let matcher file condition (specs: string) : string -> bool =
            let paths = HashSet<string> StringComparer.OrdinalIgnoreCase
            let tests = List<Regex>()

            for spec in splitList specs do
                let text = unescape (substitute known file project spec)

                let giveUp () =
                    unknownRemoves.Add(struct (spec, $"{spec} if {condition}"))

                // `$(DefaultItemExcludes)` stands for what is left out anyway.
                if isDefaultExcludes spec then
                    ()
                elif isUnknown text then
                    giveUp ()
                else
                    match locate directory text with
                    | Some path when isPattern path ->
                        match patternOf path with
                        | Some regex -> tests.Add regex
                        | None -> giveUp ()
                    | Some path -> paths.Add path |> ignore
                    | None -> giveUp ()

            fun path -> paths.Contains path || tests.Exists(fun regex -> regex.IsMatch path)

        let add file isInclude condition excludes (specs: string) =
            if specs <> "" then
                let index = operations.Count
                operations.Add(struct (isInclude, condition, excludes))

                if condition <> "" && not (conditionKeys.ContainsKey condition) then
                    conditionKeys[condition] <- closure condition

                for spec in splitList specs do
                    let text =
                        // Removes everything that is there.
                        if not isInclude && spec.Equals("@(Compile)", StringComparison.OrdinalIgnoreCase) then
                            topMark + directory + "**/*"
                        else
                            unescape (substitute known file project spec)

                    let giveUp () =
                        (if isInclude then unknownIncludes else unknownRemoves)
                            .Add(struct (spec, $"{spec} if {condition}"))

                    if isUnknown text then
                        giveUp ()
                    else
                        match locate directory text with
                        | None -> giveUp ()
                        | Some path when isPattern path ->
                            match patternOf path with
                            | Some regex ->
                                patterns.Add(struct (index, regex))

                                if
                                    isInclude
                                    && not (path.StartsWith(directory, StringComparison.OrdinalIgnoreCase))
                                then
                                    outsidePatterns.Add(struct (project, regex))
                            | None -> giveUp ()
                        | Some path ->
                            match exact.TryGetValue path with
                            | true, known -> known.Add index
                            | _ -> exact[path] <- List [ index ]

                            if
                                isInclude
                                && not (path.StartsWith(directory, StringComparison.OrdinalIgnoreCase))
                            then
                                match outside.TryGetValue path with
                                | true, projects -> projects.Add project |> ignore
                                | _ -> outside[path] <- HashSet [ project ]

        for struct (file, outer, i) in items do
            if i.Kind.StartsWith("compile", StringComparison.Ordinal) && not i.IsDefinition then
                hasInclude <- hasInclude || i.Include <> ""
                let condition = both outer i.Condition

                let excludes =
                    if i.Exclude = "" then
                        fun _ -> false
                    else
                        matcher file condition i.Exclude

                add file true condition excludes i.Include
                add file false condition (fun _ -> false) i.Remove

        let defaultExcludes =
            excluded
            |> Seq.map (fun (struct (file, condition, value)) -> matcher file condition value)
            |> List.ofSeq

        let isDefault =
            if not hasSdk then
                not hasInclude && isLenient project
            elif isExtension project [ ".fsproj" ] then
                false
            else
                isOn "enabledefaultitems" true && isOn "enabledefaultcompileitems" true

        /// One doubt for all names of files that are not known.
        let unknownNames (names: List<struct (string * string)>) (what: string) : Doubt list =
            if names.Count = 0 then
                []
            else
                let struct (first, _) = names[0]
                let all = names |> Seq.map (fun (struct (_, text)) -> text)

                [
                    {
                        Key = what + " " + closure (String.Join("\001", all))
                        Text = $"{what} {show first}, of which it is not known which files it means"
                    }
                ]

        let unknownIncludes = unknownNames unknownIncludes "compiles"
        let unknownRemoves = unknownNames unknownRemoves "leaves out"

        /// Files that the SDK never compiles by itself.
        let isLeftOut (path: string) =
            let below = path.Substring directory.Length

            below.StartsWith("bin/", StringComparison.OrdinalIgnoreCase)
            || below.StartsWith("obj/", StringComparison.OrdinalIgnoreCase)
            || (below.StartsWith '.' && below.Contains '/')
            || below.Contains "/."
               && below.IndexOf('/', below.IndexOf("/.", StringComparison.Ordinal) + 1) > 0
            || defaultExcludes |> List.exists (fun excludes -> excludes path)

        let isInSolution =
            match version.Solutions with
            | None -> true
            | Some projects -> projects.Contains project

        let state =
            {
                Home =
                    if isSwitchedOff then SwitchedOff
                    elif not isInSolution then NotInSolution
                    else InProject
                Project = project
                Condition = ""
                Reason =
                    if isSwitchedOff then
                        $"IsTestProject is false for {project}"
                    elif not isInSolution then
                        $"{project} is in no solution"
                    else
                        ""
                Doubts = []
            }

        let compiles (path: string) : Membership =
            // None: not compiled. Otherwise the condition.
            let mutable compiled =
                if
                    not isDefault
                    || not (path.StartsWith(directory, StringComparison.Ordinal))
                    || (hasSdk && isLeftOut path)
                then
                    None
                else
                    Some ""

            let mutable removedBy = ""
            let used = HashSet<string>()

            let indexes =
                Seq.append
                    (match exact.TryGetValue path with
                     | true, known -> Seq.distinct known
                     | _ -> Seq.empty)
                    (patterns
                     |> Seq.choose (fun (struct (index, regex)) -> if regex.IsMatch path then Some index else None))
                |> Seq.sort
                |> Seq.distinct

            for index in indexes do
                let struct (isInclude, condition, excludes) = operations[index]

                if condition <> "" then
                    used.Add condition |> ignore

                if isInclude then
                    if not (excludes path) then
                        compiled <-
                            match compiled with
                            | Some "" -> compiled
                            | _ when condition = "" -> Some ""
                            | None -> Some condition
                            | Some other when other = condition -> compiled
                            | Some other -> Some(boundCondition $"{other} or {condition}")
                else
                    compiled <-
                        match compiled with
                        | None -> None
                        | _ when condition = "" -> None
                        | Some "" -> Some $"not ({condition})"
                        | Some other -> Some(boundCondition $"{other} and not ({condition})")

                    removedBy <- " (Compile Remove)"

            match compiled with
            | None when not unknownIncludes.IsEmpty -> { state with Doubts = unknownIncludes }
            | None ->
                { state with
                    Home = NoProject
                    Reason = $"{project} does not compile it{removedBy}"
                }
            | Some condition ->
                { state with
                    Condition = condition
                    Doubts =
                        [
                            yield! unknownRemoves

                            if condition <> "" then
                                {
                                    Key =
                                        $"{condition} "
                                        + String.Join("\001", used |> Seq.sort |> Seq.map (fun c -> conditionKeys[c]))
                                    Text = $"compiles it only under a condition: {show condition}"
                                }
                        ]
                }

        let constants =
            collected "defineconstants"
            |> List.collect (fun (struct (condition, value)) ->
                value.Split([| ';'; ','; ' ' |], StringSplitOptions.RemoveEmptyEntries)
                |> Array.filter (fun name ->
                    not (name.Equals("$(DefineConstants)", StringComparison.OrdinalIgnoreCase)))
                |> Array.map (fun name -> struct (condition, name))
                |> List.ofArray)

        let constantsWhere (predicate: string -> string -> bool) =
            constants
            |> List.filter (fun (struct (condition, name)) -> predicate condition name)

        let always =
            constantsWhere (fun condition name -> condition = "" && not (isUnknown name))
            |> List.map (fun (struct (_, name)) -> name)
            |> set

        // Whatever is left is told apart by one key for all of it.
        let doubts =
            let all = doubts |> Seq.distinct |> List.ofSeq

            [
                for struct (key, text) in List.truncate 100 all do
                    { Key = key; Text = text }

                match List.skip (min 100 all.Length) all with
                | [] -> ()
                | struct (_, text) :: _ as rest ->
                    {
                        Key = rest |> List.map (fun (struct (key, _)) -> key) |> String.concat "\001" |> hash
                        Text = text
                    }

                if isTooMuch then
                    {
                        Key = "too much"
                        Text = "has too much in the files that apply to it, so not everything was looked at"
                    }
            ]

        {
            Files = files
            Doubts = doubts
            Remarks = List.ofSeq remarks
            Needed =
                settings.Keys
                |> Seq.filter isNeeded
                |> Seq.map (fun name -> name, (settled name "", written name))
                |> Map.ofSeq
            Unresolved = List.ofSeq unresolvedPaths
            Packages =
                packages
                |> Seq.map (fun p -> p.Key, (p.Value, closure (String.Join("\001", packageTexts[p.Key]))))
                |> Map.ofSeq
            IsExecutable = isExecutable
            IsSwitchedOff = isSwitchedOff
            IsInSolution = isInSolution
            Frameworks =
                (if frameworks.IsEmpty then [ "" ] else frameworks)
                |> List.map (fun name ->
                    {
                        Name = if isUnknown name then "?" + closure name else name
                        Symbols = always + symbolsOf name
                    })
            ConditionalSymbols =
                constantsWhere (fun condition name -> condition <> "" && not (isUnknown name))
                |> List.map (fun (struct (condition, name)) -> name, closure condition)
                |> Map.ofList
            OtherSymbols =
                constantsWhere (fun _ name -> isUnknown name)
                |> List.map (fun (struct (condition, name)) -> closure $"{name} if {condition}")
                |> String.concat "\001"
            Compiles =
                if isExtension project [ ".shproj" ] then
                    (fun _ -> state)
                else
                    compiles
        }

    let evaluationOf (project: string) =
        match evaluations.TryGetValue project with
        | true, known -> known
        | _ ->
            let found = evaluate project
            evaluations[project] <- found
            found

    member _.Find(path: string) = find path

    /// The files that apply to a project and that `Version.Read` does not have yet.
    member _.Missing(project: string) : string list =
        evaluationOf project |> ignore
        List.ofSeq unread

    /// The project files in and above the directory of a source file that can compile its language.
    member _.Above(path: string) : string list =
        let extensions = (if isCSharp path then ".csproj" else ".fsproj") :: [ ".shproj" ]

        [
            for directory in directoriesAbove path do
                match byDirectory.Value.TryGetValue directory with
                | true, projects -> yield! projects |> List.filter (fun p -> isExtension p extensions)
                | _ -> ()
        ]

    /// The files that apply to a project.
    member _.FilesOf(project: string) : HashSet<string> = (evaluationOf project).Files

    /// Whether a project may import this file by a path that could not be followed.
    member _.MayImport(project: string, path: string) : bool =
        let name = fileName path

        (evaluationOf project).Unresolved
        |> List.exists (fun spec ->
            let last = fileName (spec.Replace('\\', '/'))

            isUnknown last
            || isPattern last
            || last.Equals(name, StringComparison.OrdinalIgnoreCase))

    member internal _.Evaluation(project: string) : Evaluation = evaluationOf project

    /// Whether the files of a version say too much to look at all of it.
    member _.HasTooMuch: bool = work > version.MaxWork

    /// The projects that include a file from another directory, of those that were asked about.
    member _.Includers(path: string) : string list = includers path

    /// The best place that a source file has.
    member this.Of(path: string) : Membership =
        match this.Above path @ includers path |> List.distinct with
        | [] -> nowhere
        | projects ->
            projects
            |> List.map (fun project -> (evaluationOf project).Compiles path)
            |> List.maxBy (fun m -> m.Home, m.Condition = "", m.Doubts.IsEmpty)

// ---- Comparing both versions ----

/// How sure it is that a project runs the tests of a framework, and everything that this depends on.
let private runs (project: Evaluation) (framework: TestFramework) : Presence * string =
    let presence (id: string) =
        match project.Packages.TryFind id with
        | Some(presence, _) -> presence
        | None -> Presence.Absent

    let best (ids: string list) = ids |> List.map presence |> List.max

    let all (needed: string list list) = needed |> List.map best |> List.min

    let found =
        (framework.Runners |> List.map all)
        @ (framework.Executable |> List.map (all >> min project.IsExecutable))
        |> List.max

    let texts =
        [
            for ids in List.concat (framework.Runners @ framework.Executable) do
                for id in ids do
                    match project.Packages.TryFind id with
                    | Some(_, text) -> $"{id} {text}"
                    | None -> ()
        ]

    found, String.Join("\001", List.distinct texts)

/// What the change made uncertain about the tests of a project; empty when they run as before. When the
/// tests moved, `is` is another project, which must be as good for them as the old one.
let private newDoubts (isMove: bool) (was: Evaluation) (is: Evaluation) : string list =
    let before = was.Doubts |> List.map (fun d -> d.Key) |> HashSet

    /// Whether `dotnet test` runs its tests without the properties for executables.
    let runsByPackages (project: Evaluation) =
        let present (id: string) =
            match project.Packages.TryFind id with
            | Some(presence, _) -> presence = Presence.Present
            | None -> false

        frameworks
        |> List.exists (fun f -> f.Runners |> List.exists (List.forall (List.exists present)))

    let added =
        is.Doubts
        |> List.filter (fun d ->
            not (before.Contains d.Key)
            // It only matters for tests that the program itself runs.
            && not (
                d.Key.StartsWith("startupobject ", StringComparison.Ordinal)
                && runsByPackages is
            ))
        |> List.map (fun d -> d.Text)

    let hasRunner (project: Evaluation) =
        frameworks |> List.exists (fun f -> fst (runs project f) = Presence.Present)

    let switches =
        [
            if not (isMove && runsByPackages is) then
                for KeyValue(name, (value, text)) in was.Needed do
                    if value <> Some "" && value <> Some "false" then
                        match is.Needed.TryFind name with
                        | None
                        | Some(Some "", _) -> $"no longer sets {name}"
                        | Some(None, now) when now <> text -> $"sets {name} in a way that depends on something else"
                        | Some _ -> ()
        ]

    /// Whether something has a name like those of test runners, or may be a file that refers to one.
    let isSource (name: string) =
        name.StartsWith("import ", StringComparison.Ordinal)
        || (not (name.StartsWith("sdk ", StringComparison.Ordinal)) && bringsTests name)

    /// What a project of which it is not known how it ran tests had, and does not have any more. The
    /// packages with names like those of test runners count, or all others when there are none.
    let missing () =
        let isLost name (presence, text) =
            match is.Packages.TryFind name with
            | Some(now, textNow) -> not (now >= presence && (now = Presence.Present || textNow = text))
            | None -> true

        let brings (name: string) =
            name.StartsWith("sdk ", StringComparison.Ordinal) || isSource name

        let counts =
            if isMove && hasRunner is then
                isSource
            elif was.Packages |> Map.exists (fun name _ -> isSource name) then
                brings
            else
                fun name -> brings name || not (isHarmlessPackage name)

        [
            for KeyValue(name, known) in was.Packages do
                if counts name && isLost name known then
                    let shown =
                        name
                            .Replace("sdk ", "the SDK ")
                            .Replace("import ", "the file ")
                            .Replace("project ", "the project ")

                    $"does not refer to {show shown} as before, and to no test runner that is known"
        ]

    let runners =
        match frameworks |> List.filter (fun f -> fst (runs was f) <> Presence.Absent) with
        | [] when hasRunner is && not isMove -> []
        // Tests that move need what ran them, if that has a name like a test library.
        | [] when hasRunner is && not (was.Packages |> Map.exists (fun name _ -> isSource name)) -> []
        | [] -> missing ()
        | had ->
            [
                for framework in had do
                    let presence, text = runs was framework
                    let now, textNow = runs is framework

                    let isGone =
                        framework.Library
                        |> List.forall (fun id ->
                            match is.Packages.TryFind id with
                            | Some(presence, _) -> presence = Presence.Absent && not (was.Packages.ContainsKey id)
                            | None -> true)

                    if now = Presence.Present || (now = presence && textNow = text) then
                        ()
                    elif not isMove && isGone && hasRunner is then
                        // Without the library, tests for it would not compile.
                        ()
                    elif now = Presence.Perhaps then
                        $"refers to what runs {framework.Name} tests only under a condition"
                    else
                        $"does not refer to what runs {framework.Name} tests"
            ]

    added @ switches @ runners |> List.distinct

// ---- Tests behind `#if` ----

type private Token =
    | Name of string
    | Sign of string

let private tokens =
    Regex(@"\w+|&&|\|\||==|[!()]|\S", RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant)

/// Most different symbols in a condition for which all combinations are tried.
let private maxNames = 6

/// A condition as the scanners write it, as a function of its symbols, and these. None when it was cut, or
/// has too many of them.
let private readCondition (condition: string) : (string list * ((string -> bool) -> bool)) option =
    let mutable rest =
        [
            for m in tokens.Matches condition do
                if Char.IsLetterOrDigit m.Value[0] || m.Value[0] = '_' then
                    Name m.Value
                else
                    Sign m.Value
        ]

    let names =
        rest
        |> List.choose (fun t ->
            match t with
            | Name n when n <> "true" && n <> "false" -> Some n
            | _ -> None)
        |> List.distinct

    let mutable isRead = names.Length <= maxNames && rest.Length <= 200

    let accept sign =
        match rest with
        | Sign s :: others when s = sign ->
            rest <- others
            true
        | _ -> false

    let rec any () =
        let mutable left = every ()

        while isRead && accept "||" do
            let a, b = left, every ()
            left <- fun values -> a values || b values

        left

    and every () =
        let mutable left = equal ()

        while isRead && accept "&&" do
            let a, b = left, equal ()
            left <- fun values -> a values && b values

        left

    and equal () =
        let mutable left = single ()

        while isRead && accept "==" do
            let a, b = left, single ()
            left <- fun values -> a values = b values

        left

    and single () : (string -> bool) -> bool =
        match rest with
        | _ when not isRead -> fun _ -> false
        | Name "true" :: others ->
            rest <- others
            fun _ -> true
        | Name "false" :: others ->
            rest <- others
            fun _ -> false
        | Name name :: others ->
            rest <- others
            fun values -> values name
        | Sign "!" :: others ->
            rest <- others
            let inner = single ()
            fun values -> not (inner values)
        | Sign "(" :: others ->
            rest <- others
            let inner = any ()
            isRead <- isRead && accept ")"
            inner
        | _ ->
            isRead <- false
            fun _ -> false

    let found = if isRead then any () else (fun _ -> false)
    if isRead && rest.IsEmpty then Some(names, found) else None

/// Symbols that depend on how the build is started.
let private buildSymbols = set [ "DEBUG"; "RELEASE"; "TRACE" ]

/// Whether a project may no longer compile a test with this condition: for a framework that it still has,
/// or for none when the framework is gone. `spend` is false when there were too many combinations; then it
/// may be lost.
let private losesCondition (spend: unit -> bool) (was: Evaluation) (is: Evaluation) (condition: string) : bool =
    match readCondition condition with
    | _ when was.OtherSymbols <> is.OtherSymbols -> true
    | None -> true
    | Some(names, compiles) ->
        /// What a symbol can be; None when only that it is not known.
        let optionsFor (project: Evaluation) (framework: Framework) (name: string) : Result<bool, string> =
            if framework.Symbols.Contains name then
                Ok true
            elif buildSymbols.Contains name then
                Error name
            elif project.ConditionalSymbols.ContainsKey name then
                Error project.ConditionalSymbols[name]
            elif
                framework.Name.StartsWith '?'
                && name.StartsWith("NET", StringComparison.Ordinal)
            then
                Error framework.Name
            else
                Ok false

        let isLostIn (old: Framework) (now: Framework) =
            // Every combination of what the symbols can be before and after.
            let pairs =
                names
                |> List.map (fun name ->
                    match optionsFor was old name, optionsFor is now name with
                    | Ok a, Ok b -> name, [ a, b ]
                    | Error a, Error b when a = b -> name, [ true, true; false, false ]
                    | a, b ->
                        let values option =
                            match option with
                            | Ok value -> [ value ]
                            | Error _ -> [ true; false ]

                        name, List.allPairs (values a) (values b))

            let rec fails (chosen: Map<string, bool * bool>) pairs =
                match pairs with
                | [] when not (spend ()) -> true
                | [] -> compiles (fun n -> fst chosen[n]) && not (compiles (fun n -> snd chosen[n]))
                | (name, options) :: rest -> options |> List.exists (fun o -> fails (chosen.Add(name, o)) rest)

            fails Map.empty pairs

        was.Frameworks
        |> List.exists (fun old ->
            match is.Frameworks |> List.filter (fun now -> now.Name = old.Name) with
            | [] -> is.Frameworks |> List.forall (isLostIn old)
            | same -> same |> List.exists (isLostIn old))

/// What became worse for a file that runs in the base.
type Change =
    {
        Reason: string
        /// False when it may still run, but nothing shows it.
        IsCertain: bool
    }

/// Compares the places of files in both versions.
type Comparer(before: Projects, after: Projects, newPath: string -> string) =
    let known = Dictionary<struct (string * string), string list>()

    let losing =
        Dictionary<struct (string * string), ((string -> bool) * string list) option>()

    let mutable combinations = 0

    let spend () =
        combinations <- combinations + 1
        combinations <= maxCombinations

    let doubtsBetween (was: string) (is: string) : string list =
        if was = "" || is = "" then
            []
        else
            match known.TryGetValue(struct (was, is)) with
            | true, doubts -> doubts
            | _ ->
                let found =
                    newDoubts (newPath was <> is) (before.Evaluation was) (after.Evaluation is)

                known[struct (was, is)] <- found
                found

    /// What is not certain about the tests of a project when they come from this one.
    member _.Doubts(was: string, is: string) : string list = doubtsBetween was is

    /// What to look at about a project, although it is no reason for doubt.
    member _.Remarks(was: string, is: string) : string list =
        let before = (before.Evaluation was).Remarks |> List.map (fun d -> d.Key) |> set

        (after.Evaluation is).Remarks
        |> List.filter (fun d -> not (before.Contains d.Key))
        |> List.map (fun d -> d.Text)
        |> List.distinct

    /// Whether the change can keep a test with a condition (`#if`) from being compiled, by that condition,
    /// and the symbols that are gone. None when nothing about symbols changed.
    member _.Loses(was: string, is: string) : ((string -> bool) * string list) option =
        if was = "" || is = "" then
            None
        else
            match losing.TryGetValue(struct (was, is)) with
            | true, known -> known
            | _ ->
                let old, now = before.Evaluation was, after.Evaluation is

                let found =
                    if
                        old.Frameworks = now.Frameworks
                        && old.ConditionalSymbols = now.ConditionalSymbols
                        && old.OtherSymbols = now.OtherSymbols
                    then
                        None
                    else
                        let all (project: Evaluation) =
                            project.Frameworks |> List.map _.Symbols |> Set.unionMany

                        Some(losesCondition spend old now, Set.toList (all old - all now))

                losing[struct (was, is)] <- found
                found

    /// Whether nothing is known about how a project of the head runs tests.
    member _.HasRunner(is: string) : bool =
        let project = after.Evaluation is
        frameworks |> List.exists (fun f -> fst (runs project f) <> Presence.Absent)

    /// What became worse, if the file ran before. `isProject` tells whether what is wrong with the whole
    /// project counts.
    member _.Worse(isProject: bool, was: Membership, is: Membership) : Change option =
        let keys = was.Doubts |> List.map (fun d -> d.Key) |> HashSet

        let own =
            is.Doubts
            |> List.filter (fun d -> not (keys.Contains d.Key))
            |> List.map (fun d -> d.Text)

        if was.Home = NoProject then
            None
        elif is.Home < was.Home then
            Some { Reason = is.Reason; IsCertain = true }
        elif is.Condition <> was.Condition && is.Condition <> "" then
            Some
                {
                    Reason = $"{is.Project} compiles it only under a condition: {show is.Condition}"
                    IsCertain = true
                }
        else
            match
                own
                @ (if isProject then
                       doubtsBetween was.Project is.Project
                   else
                       [])
            with
            | [] -> None
            | doubts ->
                let shown = doubts |> List.truncate 3 |> String.concat "; it "

                let more =
                    if doubts.Length > 3 then
                        $"; and {doubts.Length - 3} more"
                    else
                        ""

                Some
                    {
                        Reason = $"{is.Project} {shown}{more}"
                        IsCertain = false
                    }

/// Whether a project has no SDK and no source files of its own. Real projects always have one of them, so
/// nothing can be said about what it compiles.
let isHollow (version: Version) (project: string) : bool =
    match version.Read project with
    | Some(MsBuild scan) ->
        scan.Imports.IsEmpty
        && not (
            scan.Items
            |> List.exists (fun i -> i.Kind.StartsWith("compile", StringComparison.Ordinal))
        )
    | _ -> true

/// Gives the tests of a scan the place of their file.
let stamp (membership: Membership) (scan: FileScan) : FileScan =
    let place (test: TestInfo) =
        { test with
            Home = membership.Home
            Project =
                if membership.Home = NoProject then
                    ""
                else
                    membership.Project
            Condition =
                match membership.Condition, test.Condition with
                | "", condition
                | condition, "" -> condition
                | outer, inner -> $"{outer} and {inner}"
        }

    if scan.Tests.IsEmpty then
        scan
    else
        { scan with
            Tests = List.map place scan.Tests
        }
