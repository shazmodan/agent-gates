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

/// Where a file belongs in one version.
type Membership =
    {
        Home: Home
        /// The project that compiles it, or that should; "" when there is none.
        Project: string
        /// The condition under which it is compiled; "" when it always is.
        Condition: string
        /// False when the project file cannot tell.
        IsCertain: bool
        /// Why it does not run, or why that is not certain.
        Reason: string
    }

let private nowhere =
    {
        Home = NoProject
        Project = ""
        Condition = ""
        IsCertain = true
        Reason = "it is not below a project"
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

let private elementsOf (scan: ProjectScan) : Element list =
    [
        for p in scan.Properties -> p.Order, Property p
        for i in scan.Items -> i.Order, Item i
        for i in scan.Imports -> i.Order, Import i
    ]
    |> List.sortBy fst
    |> List.map snd

/// Whether something in a project file refers to a library that runs tests.
let private isTestLibrary (element: Element) : bool =
    let starts (id: string) =
        [
            "microsoft.net.test.sdk"
            "xunit"
            "nunit"
            "mstest"
            "expecto"
            "yolodev.expecto"
            "tunit"
        ]
        |> List.exists (fun name -> id.StartsWith(name, StringComparison.OrdinalIgnoreCase))

    match element with
    | Item i when i.Kind = "packagereference" || i.Kind = "globalpackagereference" ->
        splitList i.Include |> List.exists starts
    | Import i -> starts i.Sdk
    | _ -> false

/// Replaces the properties whose value follows from where a file is. A path that they start is written
/// from the top of the repository, after `topMark`.
let private topMark = "\000"

let private replaceKnown (file: string) (project: string) (text: string) =
    if not (text.Contains "$(") then
        text
    else
        let name = project.Substring((directoryOf project).Length)

        let name =
            match name.LastIndexOf '.' with
            | -1 -> name
            | dot -> name.Substring(0, dot)

        [
            "$(MSBuildThisFileDirectory)", topMark + directoryOf file
            "$(MSBuildProjectDirectory)", topMark + directoryOf project
            "$(ProjectDir)", topMark + directoryOf project
            "$(MSBuildProjectName)", name
        ]
        |> List.fold
            (fun (text: string) (property, value) -> text.Replace(property, value, StringComparison.OrdinalIgnoreCase))
            text

/// A path in a project file as a path from the top of the repository. None when it leads out of it.
let private locatePath (file: string) (project: string) (spec: string) : string option =
    match replaceKnown file project spec with
    | known when known.StartsWith(topMark, StringComparison.Ordinal) ->
        resolve "" (known.Substring(topMark.Length).TrimStart('/', '\\'))
    | relative -> resolve (directoryOf project) relative

let private isUnknown (text: string) =
    text.Contains "$(" || text.Contains "@(" || text.Contains "%("

/// Deepest chain of imports that is followed.
let private maxImports = 10

/// Answers questions about one version. Keeps what it worked out, so make a new one when more files have
/// been read.
type Projects(version: Version, isLenient: string -> bool) =
    let actual = Dictionary<string, string> StringComparer.OrdinalIgnoreCase

    do
        for file in version.Files do
            actual.TryAdd(file, file) |> ignore

    let elements = Dictionary<string, Element list>()
    let unread = HashSet<string>()

    let find (path: string) =
        match actual.TryGetValue path with
        | true, file -> Some file
        | _ -> None

    let read (file: string) : Element list =
        match elements.TryGetValue file with
        | true, known -> known
        | _ ->
            match version.Read file with
            | None ->
                unread.Add file |> ignore
                []
            | Some(MsBuild scan) ->
                let found = elementsOf scan
                elements[file] <- found
                found
            | Some _ -> []

    /// The elements of a project with those of the files that apply to it, in order.
    let expand (project: string) : struct (string * Element) list =
        let seen = HashSet<string>()
        let found = List<struct (string * Element)>()

        let rec visit depth file =
            if depth <= maxImports && seen.Add file then
                for element in read file do
                    match element with
                    | Import i when i.Project <> "" ->
                        for spec in splitList i.Project do
                            // `Import` in a shared file is relative to that file.
                            locatePath file file (unescape spec)
                            |> Option.bind find
                            |> Option.iter (visit (depth + 1))
                    | Import _ -> ()
                    | _ -> ()

                    found.Add(struct (file, element))

        let above = directoriesAbove project

        for directory in above do
            find (directory + "Directory.Build.props") |> Option.iter (visit 0)

        visit 0 project

        for directory in List.rev above do
            find (directory + "Directory.Build.targets") |> Option.iter (visit 0)

        List.ofSeq found

    let expanded = Dictionary<string, struct (string * Element) list>()

    let expansion project =
        match expanded.TryGetValue project with
        | true, known -> known
        | _ ->
            let found = expand project
            expanded[project] <- found
            found

    let byDirectory =
        lazy
            (version.Files
             |> List.filter (fun file -> file.EndsWith("proj", StringComparison.OrdinalIgnoreCase))
             |> List.groupBy directoryOf
             |> dict)

    let memberships = Dictionary<string, string -> Membership>()

    /// The files that projects include although they are elsewhere, by project.
    let outside = Dictionary<string, HashSet<string>> StringComparer.OrdinalIgnoreCase

    member _.Find(path: string) = find path

    /// The files that apply to a project and that `Version.Read` does not have yet.
    member _.Missing(project: string) : string list =
        unread.Clear()
        expand project |> ignore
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
    member _.FilesOf(project: string) : Set<string> =
        expansion project |> Seq.map (fun (struct (file, _)) -> file) |> Set.ofSeq

    /// Whether a project refers to something that runs tests.
    member _.HasTestSdk(project: string) : bool =
        expansion project
        |> List.exists (fun (struct (_, element)) -> isTestLibrary element)

    /// Where a project is without looking at its files: switched off, or in no solution.
    member _.StateOf(project: string) : Membership =
        let last =
            expansion project
            |> List.fold
                (fun state (struct (_, element)) ->
                    match element with
                    | Property p when p.Name = "istestproject" ->
                        match p.Value.ToLowerInvariant() with
                        | "true" -> Some true
                        | value when value.Contains "$(" -> None
                        | _ -> Some false
                    | _ -> state)
                (Some true)

        let isInSolution =
            match version.Solutions with
            | None -> true
            | Some projects -> projects.Contains project

        let membership =
            {
                Home = InProject
                Project = project
                Condition = ""
                IsCertain = true
                Reason = ""
            }

        if last = Some false then
            { membership with
                Home = SwitchedOff
                Reason = $"IsTestProject is false for {project}"
            }
        elif not isInSolution then
            { membership with
                Home = NotInSolution
                Reason = $"{project} is in no solution"
            }
        elif last.IsNone then
            { membership with
                IsCertain = false
                Reason = $"IsTestProject of {project} depends on another property"
            }
        else
            membership

    /// Whether a project compiles a file, and how.
    member this.In(project: string) : string -> Membership =
        match memberships.TryGetValue project with
        | true, known -> known
        | _ ->
            let found = this.Prepare project
            memberships[project] <- found
            found

    member private this.Prepare(project: string) : string -> Membership =
        let state = this.StateOf project
        let directory = directoryOf project
        let contents = expansion project

        if isExtension project [ ".shproj" ] || (version.Read project).IsNone then
            fun _ -> state
        else
            let exact = Dictionary<string, List<int>> StringComparer.OrdinalIgnoreCase
            let patterns = List<struct (int * Regex)>()
            let operations = List<struct (bool * string * (string -> bool))>()
            let hasUnknownInclude = ref false
            let hasUnknownRemove = ref false
            let mutable hasInclude = false

            /// A pattern as a regular expression. None when it is too long to be matched safely.
            let toRegex (pattern: string) =
                if pattern.Length > 500 || patterns.Count >= 200 then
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

            let isPattern (spec: string) = spec.Contains '*' || spec.Contains '?'

            /// What a list of paths matches, for `Exclude`.
            let matcher file (specs: string) : string -> bool =
                let tests =
                    [
                        for spec in splitList specs do
                            // `$(DefaultItemExcludes)` stands for what is left out anyway.
                            if isUnknown (replaceKnown file project spec) then
                                if
                                    not (spec.StartsWith("$(DefaultItemExcludes", StringComparison.OrdinalIgnoreCase))
                                then
                                    hasUnknownRemove.Value <- true
                            else
                                match locatePath file project (unescape spec) with
                                | Some path when isPattern path ->
                                    match toRegex path with
                                    | Some regex ->
                                        patterns.Add(struct (-1, regex))
                                        fun (p: string) -> regex.IsMatch p
                                    | None -> hasUnknownRemove.Value <- true
                                | Some path -> fun p -> path.Equals(p, StringComparison.OrdinalIgnoreCase)
                                | None -> ()
                    ]

                if tests.IsEmpty then
                    fun _ -> false
                else
                    fun path -> List.exists (fun test -> test path) tests

            let add file isInclude condition excludes (specs: string) =
                if specs <> "" then
                    let index = operations.Count
                    operations.Add(struct (isInclude, condition, excludes))

                    for spec in splitList specs do
                        let spec =
                            // Removes everything that is there.
                            if not isInclude && spec.Equals("@(Compile)", StringComparison.OrdinalIgnoreCase) then
                                "$(MSBuildProjectDirectory)/**/*"
                            else
                                spec

                        let giveUp () =
                            if isInclude then
                                hasUnknownInclude.Value <- true
                            else
                                hasUnknownRemove.Value <- true

                        if isUnknown (replaceKnown file project spec) then
                            giveUp ()
                        else
                            match locatePath file project (unescape spec) with
                            | None -> ()
                            | Some path when isPattern path ->
                                match toRegex path with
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

            // Whether the SDK's default items are used: None for no, otherwise under which condition.
            let defaults = Dictionary<string, string option>()
            let mutable isDefaultUnknown = false
            let defaultExcludes = List<string -> bool>()
            let isFSharp = isExtension project [ ".fsproj" ]

            for struct (file, element) in contents do
                match element with
                | Item i when i.Kind.StartsWith("compile", StringComparison.Ordinal) && not i.IsDefinition ->
                    hasInclude <- hasInclude || i.Include <> ""

                    let excludes =
                        if i.Exclude = "" then
                            fun _ -> false
                        else
                            matcher file i.Exclude

                    add file true i.Condition excludes i.Include
                    add file false i.Condition (fun _ -> false) i.Remove
                | Property p when p.Name = "enabledefaultitems" || p.Name = "enabledefaultcompileitems" ->
                    match p.Value.ToLowerInvariant() with
                    | "true" ->
                        if p.Condition = "" then
                            defaults.Remove p.Name |> ignore
                    | value when value.Contains "$(" -> isDefaultUnknown <- true
                    | _ ->
                        defaults[p.Name] <-
                            if p.Condition = "" then
                                None
                            else
                                Some $"not ({p.Condition})"
                | Property p when p.Name.StartsWith("defaultitemexcludes", StringComparison.Ordinal) ->
                    defaultExcludes.Add(matcher file p.Value)
                | _ -> ()

            let hasSdk =
                contents
                |> List.exists (fun (struct (file, element)) ->
                    match element with
                    | Import i -> file = project && i.Sdk <> ""
                    | _ -> false)

            let isDefault =
                if not hasSdk then not hasInclude && isLenient project
                elif isFSharp then false
                else true

            /// Files that the SDK never compiles by itself.
            let isLeftOut (path: string) =
                let below = path.Substring directory.Length

                below.StartsWith("bin/", StringComparison.OrdinalIgnoreCase)
                || below.StartsWith("obj/", StringComparison.OrdinalIgnoreCase)
                || (below.StartsWith '.' && below.Contains '/')
                || below.Contains "/."
                   && below.IndexOf('/', below.IndexOf("/.", StringComparison.Ordinal) + 1) > 0
                || defaultExcludes.Exists(fun excludes -> excludes path)

            fun path ->
                // None: not compiled. Otherwise the condition.
                let mutable compiled =
                    if
                        not isDefault
                        || not (path.StartsWith(directory, StringComparison.Ordinal))
                        || (hasSdk && isLeftOut path)
                        || defaults.ContainsValue None
                    then
                        None
                    else
                        Some(defaults.Values |> Seq.choose id |> Seq.sort |> String.concat " and ")

                let mutable removedBy = ""

                let indexes =
                    Seq.append
                        (match exact.TryGetValue path with
                         | true, known -> Seq.distinct known
                         | _ -> Seq.empty)
                        (patterns
                         |> Seq.choose (fun (struct (index, regex)) ->
                             if index >= 0 && regex.IsMatch path then
                                 Some index
                             else
                                 None))
                    |> Seq.sort
                    |> Seq.distinct

                for index in indexes do
                    let struct (isInclude, condition, excludes) = operations[index]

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
                | None when hasUnknownInclude.Value ->
                    { state with
                        IsCertain = false
                        Reason = $"{project} includes files by a name that is computed"
                    }
                | None ->
                    { state with
                        Home = NoProject
                        IsCertain = true
                        Reason = $"{project} does not compile it{removedBy}"
                    }
                | Some condition when hasUnknownRemove.Value || (isDefaultUnknown && isDefault) ->
                    { state with
                        Condition = condition
                        IsCertain = false
                        Reason = $"{project} removes files by a name that is computed"
                    }
                | Some condition -> { state with Condition = condition }

    /// The files elsewhere that a project includes by path.
    member this.IncludedFrom(project: string) : string list =
        this.In project |> ignore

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
            |> List.map (fun project -> this.In project path)
            |> List.maxBy (fun m -> m.Home, m.IsCertain, m.Condition = "")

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

/// Whether a file that runs in the base runs less in the head.
let isWorse (before: Membership) (after: Membership) : bool =
    before.Home <> NoProject
    && (after.Home < before.Home
        || (before.IsCertain && not after.IsCertain)
        || (after.Condition <> before.Condition && after.Condition <> ""))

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

/// The projects that the solutions of both versions contain. In the head, only solutions that the base
/// had count, so that a project cannot get a solution of its own; unless one of them is gone, because
/// then a new one may have replaced it. None when no solution counts.
let solutionProjects
    (inBase: (string * FileContents) list)
    (inHead: (string * FileContents) list)
    (renames: Map<string, string>)
    : HashSet<string> option * HashSet<string> option =
    let projects solutions =
        match solutions with
        | [] -> None
        | _ ->
            let all = HashSet<string> StringComparer.OrdinalIgnoreCase

            for _, contents in solutions do
                match contents with
                | Solution projects -> all.UnionWith projects
                | _ -> ()

            Some all

    let headPaths = inHead |> List.map fst |> set

    let kept =
        inBase
        |> List.map (fun (path, _) -> renames |> Map.tryFind path |> Option.defaultValue path)

    let known = set kept

    let counted =
        if inBase.IsEmpty then
            []
        elif List.forall headPaths.Contains kept then
            inHead |> List.filter (fst >> known.Contains)
        else
            inHead

    projects inBase, projects counted

// ---- What a change to a project file can do ----

let private compileProperties =
    set [ "enabledefaultitems"; "enabledefaultcompileitems"; "istestproject" ]

/// What in a project file decides which tests are compiled and run. When it is equal in both versions,
/// the change cannot have switched tests off.
let private signature (contents: FileContents) =
    match contents with
    | MsBuild scan ->
        elementsOf scan
        |> List.choose (fun element ->
            match element with
            | Item i when i.Kind.StartsWith("compile", StringComparison.Ordinal) ->
                Some [ i.Kind; i.Include; i.Exclude; i.Remove; i.Condition ]
            | Property p when
                compileProperties.Contains p.Name
                || p.Name.StartsWith("defaultitemexcludes", StringComparison.Ordinal)
                ->
                Some [ p.Name; p.Value; p.Condition ]
            | Import i -> Some [ "import"; i.Project; i.Sdk ]
            | Item i when isTestLibrary element -> Some [ "test library"; i.Include ]
            | _ -> None)
    | _ -> []

/// Whether a change of a project file can change which tests are compiled or run.
let changesCompilation (file: ChangedFile) : bool =
    file.Change.Status <> AgentGates.Core.Diff.Modified
    || signature file.Base.Contents <> signature file.Head.Contents

/// Whether a changed file that projects import takes source files or tests away by itself.
let takesAway (file: ChangedFile) : bool =
    let parts isBad contents =
        signature contents |> List.filter isBad |> List.countBy id |> Map.ofList

    let switches (part: string list) =
        match part with
        | [ name; value; _ ] when compileProperties.Contains name ->
            not (value.Equals("true", StringComparison.OrdinalIgnoreCase))
        | name :: _ when name.StartsWith("defaultitemexcludes", StringComparison.Ordinal) -> true
        | [ _; _; exclude; remove; _ ] -> exclude <> "" || remove <> ""
        | _ -> false

    let includes (part: string list) =
        match part with
        | [ _; spec; _; _; _ ] -> spec <> ""
        | _ -> false

    let grew isBad before after =
        let before = parts isBad before

        parts isBad after
        |> Map.exists (fun part count -> count > (before |> Map.tryFind part |> Option.defaultValue 0))

    grew switches file.Base.Contents file.Head.Contents
    || grew includes file.Head.Contents file.Base.Contents

/// Properties that choose which tests run, or how.
let private runProperties =
    set
        [
            "vstesttestcasefilter"
            "runsettingsfilepath"
            "testingplatformcommandlinearguments"
            "vstesttestadapterpath"
        ]

/// Changed properties that choose which tests run.
let runNotes (file: ChangedFile) : ProjectNote list =
    let properties contents =
        match contents with
        | MsBuild scan -> scan.Properties |> List.filter (fun p -> runProperties.Contains p.Name)
        | _ -> []

    let before =
        properties file.Base.Contents |> List.map (fun p -> p.Name, p.Value) |> set

    [
        for p in properties file.Head.Contents do
            if not (before.Contains(p.Name, p.Value)) then
                {
                    Path = file.Change.Path
                    Severity = Severity.Warning
                    Message =
                        $"changes how tests are run, which is not checked: {p.Name} = {Scanning.truncate Scanning.maxExcerpt p.Value}"
                }
    ]
