/// Which project compiles and runs a test file, going by the XML of project files and solutions. Nothing
/// is evaluated: an item or property counts whatever its condition is. Pure.
module AgentGates.ChangeGuard.Compilation

open System
open System.Collections.Generic
open System.Text.RegularExpressions
open AgentGates.Core.Findings
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.MsBuildScan

/// The project files and solutions of one version of the repository.
type Version =
    {
        /// Everything that `isMsBuild` accepts, as git writes it.
        Files: string list
        /// The contents of one of `Files`. None when it has not been read.
        Read: string -> FileContents option
        /// The projects in the solutions that count. None when there are no such solutions.
        Solutions: HashSet<string> option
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

type private Element =
    | Property of MsBuildProperty
    | Item of MsBuildItem
    | Import of MsBuildImport
    | Target of MsBuildTarget

let private elementsOf (scan: ProjectScan) : Element list =
    [
        for p in scan.Properties -> p.Order, Property p
        for i in scan.Items -> i.Order, Item i
        for i in scan.Imports -> i.Order, Import i
        for t in scan.Targets -> t.Order, Target t
    ]
    |> List.sortBy fst
    |> List.map snd

// ---- What can keep tests from running ----

/// A framework for tests, and the packages that find and run its tests.
type private TestFramework =
    {
        Name: string
        /// Packages that tests need to compile. With none of them, there are no such tests.
        Library: string list
        /// Each is enough: one package of every list in it.
        Runners: string list list list
        /// Enough in a project that is an executable.
        Executable: string list list list
    }

let private testSdk = [ "microsoft.net.test.sdk" ]

let private frameworks: TestFramework list =
    let xunit3 =
        [
            "xunit.v3"
            "xunit.v3.core"
            "xunit.v3.mtp-v1"
            "xunit.v3.mtp-v2"
            "xunit.v3.mtp-off"
            "xunit.v3.core.mtp-v1"
            "xunit.v3.core.mtp-v2"
            "xunit.v3.core.mtp-off"
        ]

    let xunit = [ "xunit"; "xunit.core" ] @ xunit3

    [
        {
            Name = "xunit"
            Library = xunit
            Runners = [ [ testSdk; [ "xunit.runner.visualstudio" ]; xunit ] ]
            Executable = [ [ xunit3 ] ]
        }
        {
            Name = "NUnit"
            Library = [ "nunit" ]
            Runners = [ [ testSdk; [ "nunit3testadapter" ]; [ "nunit" ] ] ]
            Executable = [ [ [ "nunit3testadapter" ]; [ "nunit" ] ] ]
        }
        {
            Name = "MSTest"
            Library = [ "mstest"; "mstest.testframework"; "sdk mstest.sdk" ]
            Runners =
                [
                    [ [ "mstest"; "sdk mstest.sdk" ] ]
                    [ testSdk; [ "mstest.testadapter" ]; [ "mstest.testframework" ] ]
                ]
            Executable = [ [ [ "mstest.testadapter" ]; [ "mstest.testframework" ] ] ]
        }
        {
            Name = "Expecto"
            Library = [ "expecto"; "yolodev.expecto.testsdk" ]
            Runners = [ [ testSdk; [ "yolodev.expecto.testsdk" ] ] ]
            Executable = [ [ [ "expecto" ] ] ]
        }
        {
            Name = "TUnit"
            Library = [ "tunit" ]
            Runners = [ [ [ "tunit" ] ] ]
            Executable = []
        }
    ]

/// SDKs that build and test a project in the ordinary way.
let private knownSdks =
    set
        [
            "microsoft.net.sdk"
            "microsoft.net.sdk.web"
            "microsoft.net.sdk.razor"
            "microsoft.net.sdk.worker"
            "microsoft.net.sdk.windowsdesktop"
            "microsoft.net.sdk.blazorwebassembly"
            "mstest.sdk"
        ]

/// Properties of the SDK and the test platforms that decide what is compiled, imported and run. Those that
/// are interpreted are not here.
let private decisive =
    Regex(
        @"\A(vstest|testingplatform|istestingplatform|testplatform|runsettings|usemicrosofttestingplatform"
        + "|importdirectory|directorybuild|directorypackages|custombefore|customafter|importbywildcard"
        + "|importproject|importuser|excluderestorepackageimports|skipcompil|skipcopybuild|designtimebuild"
        + "|buildingproject|startupobject|(initial|default)targets|treataslocalproperty)"
        + @"|dependson\z|\Aenable.*runner\z",
        RegexOptions.NonBacktracking ||| RegexOptions.CultureInvariant
    )

/// Decisive ones that only concern the output of a test run.
let private harmless =
    set
        [
            "vstestlogger"
            "vstestresultsdirectory"
            "vstestcollect"
            "vstestblame"
            "vstestverbosity"
            "vstestnologo"
            "vstestartifactsprocessingmode"
        ]

/// Whether a property decides which tests run, and is not known to be harmless.
let isDecisive (name: string) (value: string) : bool =
    decisive.IsMatch name
    && not (harmless.Contains name)
    && not (
        value.Trim().Equals("true", StringComparison.OrdinalIgnoreCase)
        && (name = "testingplatformdotnettestsupport"
            || name = "usemicrosofttestingplatformrunner"
            || name.StartsWith("importdirectory", StringComparison.Ordinal)
            || name.StartsWith("enable", StringComparison.Ordinal))
    )

/// Whether taking a property away can keep tests from running.
let private isNeeded (name: string) =
    name.StartsWith("testingplatform", StringComparison.Ordinal)
    || name.StartsWith("istestingplatform", StringComparison.Ordinal)
    || name.StartsWith("usemicrosoft", StringComparison.Ordinal)
    || name.StartsWith("enable", StringComparison.Ordinal)

/// Properties that are interpreted, and that decide whether tests are compiled and run.
let private interpreted =
    set
        [
            "istestproject"
            "enabledefaultitems"
            "enabledefaultcompileitems"
            "outputtype"
        ]

/// Whether MSBuild finds a file by its name and directory, so that it is known where it applies.
let isFoundByDirectory (path: string) : bool =
    match path.Substring(path.LastIndexOf '/' + 1).ToLowerInvariant() with
    | "directory.build.props"
    | "directory.build.targets"
    | "directory.packages.props" -> true
    | _ -> false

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

/// Whether a target replaces or comes between the ones that compile and run tests.
let isDecisiveTarget (target: MsBuildTarget) : bool =
    let own =
        target.Name.Split([| ';'; ' ' |], StringSplitOptions.RemoveEmptyEntries)
        |> Array.exists (fun name ->
            // These are there to be defined by projects.
            name <> "beforecompile"
            && name <> "aftercompile"
            && (name.Contains "test"
                || name.Contains "compile"
                || name.StartsWith '_'
                || name.StartsWith("resolve", StringComparison.Ordinal)
                || List.contains name [ "build"; "corebuild"; "rebuild"; "restore"; "copyfilestooutputdirectory" ]))

    // The properties and items in it are read, but not its tasks.
    own
    || (target.HasTasks
        && (target.Hooks.Contains "test" || target.Hooks.Contains "compile"))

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

/// What the files that apply to a project say about its tests.
type internal Evaluation =
    {
        Files: HashSet<string>
        Doubts: Doubt list
        /// Names and values of the decisive properties.
        Switches: Map<string, string>
        /// The packages, with whether they can be used and everything that this depends on.
        Packages: Map<string, Presence * string>
        IsExecutable: Presence
        IsSwitchedOff: bool
        IsInSolution: bool
        /// The symbols for `#if` that the project defines.
        Symbols: Set<string>
        Compiles: string -> Membership
    }

/// Deepest chain of imports that is followed.
let private maxImports = 10

/// Most elements that are looked at for all projects of a version together.
let private maxWork = 4_000_000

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
    | _ -> Scanning.prefix 400 $"{outer} and {inner}"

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
        let mutable isTooMuch = false

        let spend (amount: int) =
            work <- work + amount

            if work > maxWork then
                isTooMuch <- true

        /// A text with the values of all properties and items that it depends on.
        let closure (text: string) =
            let sb = Text.StringBuilder(text)
            let seen = HashSet<string>()
            let waiting = Queue [ text ]

            while waiting.Count > 0 && not isTooMuch do
                let text = waiting.Dequeue()
                spend (1 + text.Length / 100)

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

        let onProperty file condition (p: MsBuildProperty) =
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

            if
                interpreted.Contains p.Name
                || p.Name.StartsWith("targetframework", StringComparison.Ordinal)
            then
                addTo settings p.Name (struct (condition, Option.defaultValue p.Value value))
            elif p.Name.StartsWith("defaultitemexcludes", StringComparison.Ordinal) then
                excluded.Add(struct (file, condition, p.Value))
            elif isDecisive p.Name p.Value then
                addTo switches p.Name written

        let onTarget (target: MsBuildTarget) =
            if isDecisiveTarget target then
                // Its elements are looked at too, but also by what they do to other targets.
                doubt $"target {target.Name} {target.Hooks} {target.Digest}" $"has the target {show target.Name}"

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
                        | Property p -> onProperty file condition p
                        | Item i -> items.Add(struct (file, condition, i))
                        | Target t -> onTarget t
                        | Import i when i.Project <> "" -> import depth (both condition i.Condition) file i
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
                                doubt $"sdk {sdk} {condition}" $"uses the SDK {show i.Sdk}"

        and import depth condition file i =
            for spec in splitList i.Project do
                let text = unescape (substitute known file project spec)

                let unresolved why =
                    let text = $"imports {show spec}, which {why}"
                    addTo packageTexts $"import {spec}" ""
                    packages[$"import {spec}"] <- Presence.Present
                    doubt ($"import {why} " + closure $"{spec} if {condition}") text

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
                    | None -> unresolved "is not in the repository"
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
                        | None -> unresolved "is not in the repository"

        // The order in which MSBuild reads them.
        findAbove "Directory.Build.props" directory |> Option.iter (visit 0 "")
        extensionsOf project ".props" |> List.iter (visit 0 "")
        findAbove "Directory.Packages.props" directory |> Option.iter (visit 0 "")
        visit 0 "" project
        find (project + ".user") |> Option.iter (visit 0 "")
        extensionsOf project ".targets" |> List.iter (visit 0 "")
        findAbove "Directory.Build.targets" directory |> Option.iter (visit 0 "")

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

        let targets =
            [
                for name in [ "targetframework"; "targetframeworks" ] do
                    match settings.TryGetValue name with
                    | true, values ->
                        for struct (_, value) in values do
                            yield! splitList (value.ToLowerInvariant())
                    | _ -> ()
            ]
            |> List.distinct

        for target in targets do
            if target.StartsWith("netstandard", StringComparison.Ordinal) then
                doubt $"framework {target}" $"targets {show target}, for which no tests are run"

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
                    $"{i.Include}|{i.Update}|{i.Remove}|{i.IncludeAssets}|{i.ExcludeAssets}|{condition}"

                /// Changes what is known about the packages that a name means.
                let change (name: string) (presence: Presence) =
                    let matching =
                        if isUnknown name || isPattern name then
                            spend packages.Count
                            List.ofSeq packages.Keys
                        else
                            [ name ]

                    for id in matching do
                        if packages.ContainsKey id && not (id.StartsWith "import " || id.StartsWith "sdk ") then
                            packages[id] <- min packages[id] presence
                            addTo packageTexts id describe

                if i.IsDefinition then
                    if not isUsable then
                        doubt $"assets {describe}" "leaves out parts of every package"
                else
                    for name in names i.Include do
                        if isUnknown name then
                            doubt ("package " + closure describe) $"refers to packages by the computed name {show name}"
                        else
                            let now =
                                if not isUsable then Presence.Absent
                                elif condition <> "" then Presence.Perhaps
                                else Presence.Present

                            match packages.TryGetValue name with
                            | true, before when before > now && condition <> "" -> ()
                            | _ -> packages[name] <- now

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
                            | Some regex -> patterns.Add(struct (index, regex))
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
                            | Some other -> Some(Scanning.prefix 400 $"{other} or {condition}")
                else
                    compiled <-
                        match compiled with
                        | None -> None
                        | _ when condition = "" -> None
                        | Some "" -> Some $"not ({condition})"
                        | Some other -> Some(Scanning.prefix 400 $"{other} and not ({condition})")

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
                                    Text = $"compiles it only under a condition: {condition}"
                                }
                        ]
                }

        let symbols =
            let names = List<string>()

            match assigned.TryGetValue "defineconstants" with
            | true, values ->
                for value in values do
                    names.AddRange(
                        value.Split([| ';'; ','; ' ' |], StringSplitOptions.RemoveEmptyEntries)
                        |> Array.filter (isUnknown >> not)
                    )
            | _ -> ()

            for target in targets do
                let isNumber = target.Length > 3 && Char.IsAsciiDigit target[3]

                if target.StartsWith("net", StringComparison.Ordinal) && isNumber then
                    let framework = target.Split('-')[0]
                    names.Add(framework.Replace('.', '_').ToUpperInvariant())

                    if not (target.Contains '.') then
                        names.Add "NETFRAMEWORK"

            Set.ofSeq names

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
            Switches = switches |> Seq.map (fun s -> s.Key, String.Join("\001", s.Value)) |> Map.ofSeq
            Packages =
                packages
                |> Seq.map (fun p -> p.Key, (p.Value, closure (String.Join("\001", packageTexts[p.Key]))))
                |> Map.ofSeq
            IsExecutable = isExecutable
            IsSwitchedOff = isSwitchedOff
            IsInSolution = isInSolution
            Symbols = symbols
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

    /// Whether a project imports files that were not found.
    member _.HasUnknownImports(project: string) : bool =
        (evaluationOf project).Packages
        |> Map.exists (fun name _ -> name.StartsWith("import ", StringComparison.Ordinal))

    member internal _.Evaluation(project: string) : Evaluation = evaluationOf project

    /// Whether the files of a version say too much to look at all of it.
    member _.HasTooMuch: bool = work > maxWork

    /// The symbols for `#if` that a project defines.
    member _.SymbolsOf(project: string) : Set<string> = (evaluationOf project).Symbols

    /// The files elsewhere that a project includes by path.
    member _.IncludedFrom(project: string) : string list =
        evaluationOf project |> ignore

        [
            for KeyValue(path, projects) in outside do
                if projects.Contains project then
                    path
        ]

    /// The best place that a source file has.
    member this.Of(path: string) : Membership =
        let elsewhere =
            match outside.TryGetValue path with
            | true, projects -> List.ofSeq projects
            | _ -> []

        match this.Above path @ elsewhere |> List.distinct with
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

    let added =
        is.Doubts
        |> List.filter (fun d -> not (before.Contains d.Key))
        |> List.map (fun d -> d.Text)

    let switches =
        [
            if not isMove then
                for KeyValue(name, _) in was.Switches do
                    if isNeeded name && not (is.Switches.ContainsKey name) then
                        $"no longer sets {name}"
        ]

    let hasRunner (project: Evaluation) =
        frameworks |> List.exists (fun f -> fst (runs project f) = Presence.Present)

    let runners =
        match frameworks |> List.filter (fun f -> fst (runs was f) <> Presence.Absent) with
        | [] when hasRunner is -> []
        | [] when isMove -> []
        | [] ->
            // How it ran tests is not known, so nothing may be missing.
            [
                for KeyValue(name, (presence, text)) in was.Packages do
                    let shown = name.Replace("sdk ", "the SDK ").Replace("import ", "the file ")

                    match is.Packages.TryFind name with
                    | Some(now, textNow) when now >= presence && (now = Presence.Present || textNow = text) -> ()
                    | Some _ -> $"refers to {show shown} in another way, and to no test runner that is known"
                    | None -> $"no longer refers to {show shown}, and to no test runner that is known"
            ]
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
                    Reason = $"{is.Project} compiles it only under a condition: {is.Condition}"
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

// ---- Solutions ----

/// The projects that the solutions of both versions contain. In the head, a solution counts when the base
/// had it. A new one only counts when it replaces one that is gone: it must have all projects of that one,
/// so that a project cannot get a solution of its own. None when there are no solutions at all.
let solutionProjects
    (inBase: (string * FileContents) list)
    (inHead: (string * FileContents) list)
    (newPath: string -> string)
    (existsInHead: string -> bool)
    : HashSet<string> option * HashSet<string> option =
    let projectsOf contents =
        match contents with
        | Solution projects -> projects |> List.map (fun p -> p.Path)
        | _ -> []

    let union solutions =
        if List.isEmpty solutions then
            None
        else
            Some(HashSet(Seq.collect (snd >> projectsOf) solutions, StringComparer.OrdinalIgnoreCase))

    let before = inBase |> List.map fst |> set
    let after = inHead |> List.map fst |> set

    let gone =
        inBase
        |> List.filter (fun (path, _) -> not (after.Contains path))
        |> List.map (fun (_, contents) -> projectsOf contents |> List.map newPath |> List.filter existsInHead)
        |> List.filter (List.isEmpty >> not)

    let counts (path, contents) =
        before.Contains path
        || (not gone.IsEmpty
            && (let projects = HashSet(projectsOf contents, StringComparer.OrdinalIgnoreCase)
                gone |> List.exists (List.forall projects.Contains)))

    let counted =
        match union (List.filter counts inHead) with
        | None when not inHead.IsEmpty && not inBase.IsEmpty -> Some(HashSet())
        | counted -> counted

    union inBase, (if inBase.IsEmpty then None else counted)

/// The configurations in which a solution built a project, and does not any more.
let lostConfigurations (before: SolutionProject) (after: SolutionProject) : string list =
    let wasBuilt configuration =
        if before.Built.IsEmpty then
            not (List.contains configuration before.NotBuilt)
        else
            List.contains configuration before.Built

    after.NotBuilt |> List.filter wasBuilt

// ---- Files that apply to no project that is known ----

/// What in a file decides which tests are compiled and run, one text for each.
let private decisions (contents: FileContents) : string list =
    match contents with
    | MsBuild scan ->
        [
            for p in scan.Properties do
                if
                    interpreted.Contains p.Name
                    || p.Name.StartsWith("defaultitemexcludes", StringComparison.Ordinal)
                    || isDecisive p.Name p.Value
                then
                    $"{p.Name}={p.Value} if {p.Condition}"

            for i in scan.Items do
                if
                    i.Kind.StartsWith("compile", StringComparison.Ordinal)
                    && i.Exclude + i.Remove <> ""
                then
                    $"{i.Kind} {i.Exclude}|{i.Remove} if {i.Condition}"
                elif i.Kind = "packagereference" && i.Remove + i.ExcludeAssets <> "" then
                    $"{i.Kind} {i.Include}|{i.Update}|{i.Remove}|{i.ExcludeAssets} if {i.Condition}"

            for t in scan.Targets do
                if isDecisiveTarget t then
                    $"target {t.Name} {t.Hooks} {t.Digest}"
        ]
    | Options lines ->
        [
            for line in lines do
                let line = line.TrimStart('-', '/')

                let name, value =
                    match line.IndexOf ':' with
                    | -1 -> line.ToLowerInvariant(), ""
                    | i -> line.Substring(0, i).ToLowerInvariant(), line.Substring(i + 1)

                match name with
                | "p"
                | "property" ->
                    for assignment in value.Split([| ';'; ',' |], StringSplitOptions.RemoveEmptyEntries) do
                        let name = assignment.Split('=')[0]
                        let name = name.Trim([| ' '; '"' |]).ToLowerInvariant()
                        let value = assignment.Substring(assignment.IndexOf '=' + 1)
                        let value = value.Trim([| ' '; '"' |])

                        if
                            interpreted.Contains name
                            || name.StartsWith("defaultitemexcludes", StringComparison.Ordinal)
                            || name = "defineconstants"
                            || isDecisive name value
                        then
                            line
                | "t"
                | "target"
                | "ignoreprojectextensions"
                | "ignore"
                | "noautoresponse"
                | "noautorsp" -> line
                | _ when not (line.Contains ':') && not (Seq.forall (fun c -> Char.IsAsciiLetter c) line) ->
                    // The name of a project or a file with more options.
                    line
                | _ -> ()
        ]
    | _ -> []

/// What a change of a file adds to what decides which tests are compiled and run.
let newDecisions (file: ChangedFile) : string list =
    decisions file.Head.Contents
    |> List.except (decisions file.Base.Contents)
    |> List.distinct

/// Targets that a change of a file adds or changes and that are not decisive by their name.
let newTargets (file: ChangedFile) : string list =
    let targets contents =
        match contents with
        | MsBuild scan ->
            scan.Targets
            |> List.filter (fun t -> t.HasTasks && not (isDecisiveTarget t))
            |> List.map (fun t -> t.Name, (t.Hooks, t.Digest))
        | _ -> []

    targets file.Head.Contents
    |> List.except (targets file.Base.Contents)
    |> List.map fst
    |> List.distinct
