/// IO shell: reads the change from git and the working tree, and scans both versions of every
/// changed file. Nothing from the repository is executed (plan 01 §4).
module AgentGates.ChangeGuard.Collect

open System
open System.Collections.Generic
open System.IO
open System.Text
open System.Threading
open AgentGates.Core
open AgentGates.Core.Paths
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.Settings

/// Why the change could not be read.
type CollectError =
    | Git of Git.GitError
    | InvalidDiff of string
    | TooManyFiles of count: int
    | PathTooDeep of path: string
    | HiddenFiles of count: int * first: string

/// Largest file scanned, in bytes (00 §12.3).
let maxFileSize = 2 * 1024 * 1024

/// Most changed files analyzed in one run (00 §12.3).
let maxFiles = 20_000

/// After this many parser timeouts, no more files are scanned. Each timeout costs its full waiting
/// time and leaves a busy thread behind, so hostile files must not add up.
let maxTimeouts = 3

/// The limits for looking for removed tests in unchanged files.
type internal SearchLimits =
    {
        /// Most test files scanned (plan 01 §7).
        Files: int
        /// Most time for starting work. Work that has started can take its own limit longer.
        Time: TimeSpan
        /// Most names searched for.
        Texts: int
        /// Most names in one git command.
        TextsPerCommand: int
        /// With more files than this, one more search is cheaper than parsing them.
        ManyFiles: int
        /// Most unchanged project files that are read.
        ProjectFiles: int
        /// Most work for the project files of a version, as in `Compilation.Version`.
        ProjectWork: int
    }

let internal defaultLimits: SearchLimits =
    {
        Files = 5_000
        Time = TimeSpan.FromSeconds 60.0
        Texts = 500
        TextsPerCommand = 100
        ManyFiles = 50
        ProjectFiles = 2_000
        ProjectWork = 4_000_000
    }

/// Longest name searched for: a command line on Windows holds 32 767 characters.
let private maxSearchText = 200

/// Files read and scanned at the same time.
let private parallelism = 8

/// Both ends of a long path, safe to print.
let private nameLongPath (path: string) : string =
    let path = Text.sanitizeForTerminal path

    if path.Length <= 200 then
        path
    else
        path.Substring(0, 80) + "…" + path.Substring(path.Length - 120)

/// A human-readable description of a collect error.
let describe (error: CollectError) : string =
    match error with
    | Git e -> AgentGates.Core.Git.describe e
    | InvalidDiff reason -> $"could not read the diff: {Text.sanitizeForTerminal reason}"
    | TooManyFiles count -> $"{count} changed files; at most {maxFiles} can be analyzed"
    | PathTooDeep path -> $"path is too long or has too many directories to be analyzed: {nameLongPath path}"
    | HiddenFiles(count, first) ->
        $"git was told to ignore changes of {count} tracked files, such as {nameLongPath first}; "
        + "undo that with git update-index --no-skip-worktree --no-assume-unchanged, or check a commit with --head"

/// The content of one version of a file.
type private Content =
    | Missing
    | Unreadable of reason: string
    | Content of string

let private tooLarge = Unreadable "file is larger than 2 MB; not scanned"

/// Content from decoded text: a NUL means a binary file or an encoding such as UTF-16.
let private ofText (text: string) =
    if text.Contains '\000' then
        Unreadable "file is not UTF-8 text; not scanned"
    else
        Content text

/// Where the files of both versions are read from.
type private Source =
    {
        Repo: Git.Repo
        Blobs: Git.BlobReader
    }

let private readCommitted (source: Source) (sha: string) (path: RepoPath) : Async<Result<Content, CollectError>> =
    async {
        match! source.Blobs.Read(sha, path, maxFileSize) with
        | Error e -> return Error(Git e)
        | Ok Git.TooLarge -> return Ok tooLarge
        | Ok(Git.Text text) -> return Ok(ofText text)
    }

let private readWorkingTree (repo: Git.Repo) (path: RepoPath) : Content =
    match Paths.resolveWithin repo.Root path with
    | Error e -> Unreadable(Paths.describe e + "; not scanned")
    | Ok full ->
        try
            let info = FileInfo full

            if not (isNull info.LinkTarget) then
                Unreadable "file is a symbolic link; not scanned"
            else
                // Read at most one byte past the limit, whatever the size was a moment ago.
                use stream = info.OpenRead()
                let buffer = Array.zeroCreate<byte>(int (min stream.Length (int64 maxFileSize)) + 1)
                let count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream = false)

                if count > maxFileSize then
                    tooLarge
                else
                    let text = Encoding.UTF8.GetString(buffer, 0, count)
                    ofText (if text.StartsWith '\uFEFF' then text.Substring 1 else text)
        with
        | :? IOException
        | :? UnauthorizedAccessException -> Unreadable "file could not be read; not scanned"

/// Scans a file unless the run has had `maxTimeouts` parser timeouts, which are counted in `timeouts`.
let private scanContent (timeouts: int ref) (scanner: Scanner) (path: string) (content: Content) : FileScan =
    match content with
    | Missing -> emptyScan
    | Unreadable reason -> skipped reason
    | Content _ when Volatile.Read &timeouts.contents >= maxTimeouts ->
        { emptyScan with
            Skipped = Some "too many other files took too long to parse; not scanned"
        }
    | Content text ->
        let scan = scanner path text

        if scan.TimedOut then
            Interlocked.Increment &timeouts.contents |> ignore

        scan

let private repoPath (path: string) : Result<RepoPath, CollectError> =
    Paths.ofGitPath path |> Result.mapError (Git.InvalidPath >> Git)

let private readVersion (source: Source) (sha: string option) (path: RepoPath) =
    match sha with
    | Some sha -> readCommitted source sha path
    | None -> async { return Ok(readWorkingTree source.Repo path) }

/// The part of a removed test's name to look for: the longest one without characters that can be
/// written in another way, or that stand for something else.
let private searchText (test: TestInfo) : string =
    let isPlain (c: char) =
        not (Char.IsControl c || Char.IsSurrogate c || "\"\\{}%*".Contains c)

    let mutable best = struct (0, 0)
    let mutable start = 0

    for i in 0 .. test.Name.Length do
        if i = test.Name.Length || not (isPlain test.Name[i]) then
            let struct (_, length) = best

            if i - start > length then
                best <- struct (start, i - start)

            start <- i + 1

    let struct (start, length) = best
    test.Name.Substring(start, min length maxSearchText)

/// The name of the class or module of a test, when it can be searched for.
let private containerName (test: TestInfo) : string option =
    // The name of the test can have dots; that of an Expecto test is in quotes.
    let container =
        match test.Identity.IndexOf(".\"", StringComparison.Ordinal) with
        | -1 when test.Identity.EndsWith("." + test.Name, StringComparison.Ordinal) ->
            test.Identity.Substring(0, test.Identity.Length - test.Name.Length - 1)
        | -1 -> ""
        | quote -> test.Identity.Substring(0, quote)

    let name = container.Substring(container.LastIndexOf '.' + 1)

    if
        name <> ""
        && name.Length <= maxSearchText
        && name |> Seq.forall (fun c -> Char.IsAsciiLetterOrDigit c || c = '_')
    then
        Some name
    else
        None

/// Looks in the unchanged test files for tests that the changed ones lost. Only files that contain the
/// name are parsed. What is not found, for whatever reason, stays removed: so a file that cannot be
/// scanned and every limit here lead to a finding, and only when a test was removed.
let private searchUnchanged
    (limits: SearchLimits)
    (timeouts: int ref)
    (optionsFor: string -> ScanOptions)
    (scannerFor: ScanOptions -> string -> Scanner option)
    (source: Source)
    (headSha: string option)
    (placeInHead: string list -> Async<string -> Compilation.Membership>)
    (files: ChangedFile list)
    : Async<UnchangedSearch> =
    let removed = (TestRules.compare files).Removed |> List.map fst
    let watch = Diagnostics.Stopwatch.StartNew()
    let isLate () = watch.Elapsed > limits.Time
    let texts = removed |> List.map searchText |> List.distinct

    let searched =
        texts
        |> List.filter (String.IsNullOrWhiteSpace >> not)
        |> List.truncate limits.Texts

    async {
        let problem = ref None

        let give reason =
            problem.Value <- Option.orElse (Some reason) problem.Value

        if searched.Length < texts.Length then
            give "too many names, or names that cannot be searched for"

        /// The files with one of the texts, in as many commands as needed.
        let containing wholeWords texts =
            async {
                let paths = HashSet<string>()

                for some in List.chunkBySize limits.TextsPerCommand texts do
                    if isLate () then
                        give "it took too long"
                    else
                        match! Git.filesContaining source.Repo headSha wholeWords some with
                        | Ok more -> paths.UnionWith more
                        | Error e -> give (AgentGates.Core.Git.describe e)

                return paths
            }

        let! found = containing false searched
        let containers = removed |> List.map containerName |> List.distinct

        // A name like "Execute" is in every file. The class or module must be there too.
        if
            found.Count > limits.ManyFiles
            && containers.Length <= limits.TextsPerCommand
            && List.forall Option.isSome containers
        then
            let! alsoContainer = containing true (List.choose id containers)
            found.IntersectWith alsoContainer

        for file in files do
            found.Remove file.Change.Path |> ignore

        match found |> Seq.filter (Globs.isWithinLimits >> not) |> Seq.sort |> List.ofSeq with
        | [] -> ()
        | first :: _ as tooDeep ->
            found.ExceptWith tooDeep
            give $"a path is too long or has too many directories: {nameLongPath first}"

        let candidates =
            found
            |> Seq.sort
            |> Seq.choose (fun path ->
                let options = optionsFor path

                match (if options.IsTestFile then scannerFor options path else None), Paths.ofGitPath path with
                | Some scanner, Ok repoPath -> Some(path, scanner, repoPath)
                | _ -> None)
            |> List.ofSeq

        if candidates.Length > limits.Files then
            give $"more than {limits.Files} files contain the name"

        let wanted = HashSet(removed |> List.map (fun t -> struct (t.Identity, t.Body)))

        /// The wanted tests in a file, and whether the file was searched.
        let search (path, scanner, repoPath) =
            async {
                if isLate () then
                    return [], Some "it took too long"
                else
                    match! readVersion source headSha repoPath with
                    | Error e -> return [], Some(describe e)
                    | Ok content ->
                        let scan = scanContent timeouts scanner path content

                        return
                            scan.Tests
                            |> List.filter (fun t -> wanted.Contains(struct (t.Identity, t.Body)))
                            |> List.map (fun t -> path, t),
                            Option.orElse scan.Invalid scan.Skipped
                            |> Option.map (fun reason -> $"{path}: {reason}")
            }

        let! results =
            Async.Parallel(candidates |> List.truncate limits.Files |> List.map search, parallelism)

        results |> Seq.choose snd |> Seq.tryHead |> Option.iter give

        let copies = results |> Seq.collect fst |> List.ofSeq

        let! placeOf =
            match copies with
            | [] -> async.Return(fun _ -> failwith "there are no copies")
            | _ -> copies |> List.map fst |> List.distinct |> placeInHead

        let place (path, tests) =
            let scan =
                { emptyScan with
                    Tests = List.map snd tests
                }

            (Compilation.stamp (placeOf path) scan).Tests

        return
            {
                Tests = copies |> List.groupBy fst |> List.collect place
                Incomplete = problem.Value
            }
    }

/// The number of lines of an untracked file that no scanner reads, up to a limit; 0 for a binary file.
let private countLines (repo: Git.Repo) (limit: int) (path: string) : int =
    match Paths.ofGitPath path |> Result.bind (Paths.resolveWithin repo.Root) with
    | Error _ -> 0
    | Ok full ->
        try
            let info = FileInfo full

            if not (isNull info.LinkTarget) then
                0
            else
                use stream = info.OpenRead()
                let buffer = Array.zeroCreate<byte>(int (min stream.Length (int64 maxFileSize)))
                let count = stream.ReadAtLeast(buffer, buffer.Length, throwOnEndOfStream = false)
                let text = ReadOnlySpan(buffer, 0, count)
                let ends = text.Count(byte '\n')

                if text.Contains 0uy then
                    0
                elif count > 0 && text[count - 1] <> byte '\n' then
                    min limit (ends + 1)
                else
                    min limit ends
        with
        | :? IOException
        | :? UnauthorizedAccessException -> 0

let private oldPath (change: Diff.FileChange) =
    match change.Status with
    | Diff.Renamed old -> old
    | _ -> change.Path

let private existsInBase (change: Diff.FileChange) = change.Status <> Diff.Added

let private existsInHead (change: Diff.FileChange) = change.Status <> Diff.Deleted

let private nameOf (path: string) =
    path.Substring(path.LastIndexOf '/' + 1)

/// The files of both versions, from the files that the head has (untracked ones may be missing) and the
/// change.
let private versions (listed: string list) (files: (Diff.FileChange * bool) list) : string list * string list =
    let gone =
        files
        |> List.collect (fun (change, _) ->
            match change.Status with
            | Diff.Deleted -> [ change.Path ]
            | Diff.Renamed old -> [ old ]
            | _ -> [])

    let added =
        files
        |> List.collect (fun (change, isUntracked) ->
            match change.Status with
            | Diff.Added
            | Diff.Renamed _ -> [ change.Path ]
            | _ when isUntracked -> [ change.Path ]
            | _ -> [])

    let isAdded = HashSet added
    (listed |> List.filter (isAdded.Contains >> not)) @ gone, listed @ added

/// Most files with settings for running tests of which it is looked up whether something uses them. The
/// others count as used.
let private maxSettingsSearches = 20

/// What the project files and solutions mean for the tests of the change.
type private Placed =
    {
        /// The changed files, with the places of their tests.
        Files: ChangedFile list
        Projects: ProjectChanges
        /// The places of other files in the head.
        InHead: string list -> Async<string -> Compilation.Membership>
        /// What to say about moves between these projects.
        Moves: (string * string) list -> Async<Map<string * string, Findings.Severity * string>>
    }

/// Finds out which tests of the change, and which unchanged test files, are not compiled and run as before.
/// Reads unchanged project files and solutions, but only those that matter. `baseFiles` and `headFiles` are
/// only project files and the like, `listed` is everything that the head has, perhaps with files that the
/// change deletes or adds, and `sources` are the unchanged source files.
let private placeTests
    (limits: SearchLimits)
    (timeouts: int ref)
    (options: VersionOptions)
    (scannerFor: ScanOptions -> string -> Scanner option)
    (source: Source)
    (headSha: string option)
    (baseFiles: string list)
    (headFiles: string list)
    (listed: string list)
    (sources: string list)
    (files: ChangedFile list)
    : Async<Placed> =
    let watch = Diagnostics.Stopwatch.StartNew()
    let notes = List<ProjectNote>()

    let note severity path message =
        notes.Add
            {
                Path = path
                Severity = severity
                Message = message
            }

    let warn = note Findings.Severity.Warning
    let fail = note Findings.Severity.Error

    // The contents of changed files in both versions, and of the unchanged ones read so far.
    let changedBase = Dictionary<string, FileContents>()
    let changedHead = Dictionary<string, FileContents>()

    for file in files do
        if existsInBase file.Change then
            changedBase[oldPath file.Change] <- file.Base.Contents

        if existsInHead file.Change then
            changedHead[file.Change.Path] <- file.Head.Contents

    /// Whether a file has fewer tests than before, or has them elsewhere. Without its project nothing else
    /// tells whether that matters.
    let losesTests (file: ChangedFile) =
        let tests (scan: FileScan) =
            scan.Tests @ scan.UncheckedTests
            |> List.map (fun t -> t.Identity, t.Condition, t.Skipped.IsSome)

        match file.Change.Status, tests file.Base with
        | _, [] -> false
        | (Diff.Deleted | Diff.Renamed _), _ -> true
        | _, before -> not (List.except (tests file.Head) before).IsEmpty

    /// The first changed file that decides which tests run, or that loses some, if there is one.
    let firstRelevant =
        files
        |> List.tryPick (fun f ->
            let path = f.Change.Path

            if MsBuildScan.isMsBuild path || MsBuildScan.isSolution path || losesTests f then
                Some path
            else
                None)
        |> Option.defaultValue ""

    let isRelevant = firstRelevant <> ""

    let unchanged = Collections.Concurrent.ConcurrentDictionary<string, FileContents>()
    let hasTooMany = ref false

    /// Scans the only version of an unchanged file.
    let scanUnchanged path =
        async {
            match scannerFor (options.Head path) path, Paths.ofGitPath path with
            | Some scanner, Ok repoPath ->
                match! readVersion source headSha repoPath with
                | Ok content -> return scanContent timeouts scanner path content
                | Error e -> return skipped (describe e)
            | _ -> return emptyScan
        }

    let readUnchanged (paths: string list) =
        async {
            let wanted =
                paths
                |> List.distinct
                |> List.filter (fun path -> not (unchanged.ContainsKey path) && Globs.isWithinLimits path)

            let room = max 0 (limits.ProjectFiles - unchanged.Count)

            if wanted.Length > room && not hasTooMany.Value then
                hasTooMany.Value <- true

                (if isRelevant then fail else warn)
                    wanted[room]
                    "too many project files to find out which tests they compile; not all were read"

            for path in List.skip (min room wanted.Length) wanted do
                unchanged[path] <- NoContents

            let readOne path =
                async {
                    let! scan = scanUnchanged path
                    unchanged[path] <- scan.Contents
                    return scan.Skipped |> Option.map (fun reason -> path, reason)
                }

            let! problems =
                Async.Parallel(wanted |> List.truncate room |> List.map readOne, parallelism)

            for path, reason in Seq.choose id problems do
                warn path $"unchanged file that decides which tests run: {reason}"
        }

    let contentsIn (changed: Dictionary<string, FileContents>) path =
        match changed.TryGetValue path with
        | true, contents -> Some contents
        | _ ->
            match unchanged.TryGetValue path with
            | true, contents -> Some contents
            | _ when not (Globs.isWithinLimits path) -> Some NoContents
            | _ -> None

    let hasEither predicate (file: ChangedFile) =
        predicate file.Change.Path || predicate (oldPath file.Change)

    let projectFiles = files |> List.filter (hasEither MsBuildScan.isMsBuild)

    let isTestFile path =
        Globs.isWithinLimits path
        && ((options.Base path).IsTestFile || (options.Head path).IsTestFile)

    let changedTests =
        files
        |> List.filter (fun f ->
            (f.IsTestFile && Compilation.isSource (oldPath f.Change))
            || not f.Head.Tests.IsEmpty)

    let editorConfigs =
        headFiles
        |> List.filter (fun path -> (nameOf path).Equals(".editorconfig", StringComparison.OrdinalIgnoreCase))

    // Files that no project or solution names, but that can change how tests are built and run.
    let settingsFiles =
        files
        |> List.filter (
            hasEither (fun path ->
                MsBuildScan.isOptions path
                || MsBuildScan.isForSolution path
                || MsBuildScan.isGlobalJson path
                || MsBuildScan.isFilter path
                || MsBuildScan.isRunSettings path)
        )

    // Other files whose names project files can have in an import or in `Exists`.
    let nameable =
        files
        |> List.filter (fun f ->
            not (hasEither MsBuildScan.isMsBuild f)
            && (f.Change.Status <> Diff.Modified
                || (scannerFor (options.Head f.Change.Path) f.Change.Path).IsNone))
        |> List.collect (fun f -> [ f.Change.Path; oldPath f.Change ])
        |> List.filter (fun path -> not (path.EndsWith(".md", StringComparison.OrdinalIgnoreCase)))
        |> List.map nameOf
        |> List.distinct

    let renames =
        files
        |> List.choose (fun f ->
            match f.Change.Status with
            | Diff.Renamed old -> Some(old, f.Change.Path)
            | _ -> None)
        |> Map.ofList

    let renamedFrom =
        renames |> Map.toSeq |> Seq.map (fun (old, now) -> now, old) |> dict

    let newPath path =
        renames |> Map.tryFind path |> Option.defaultValue path

    async {
        /// The project files that name one of the changed files.
        let! naming =
            async {
                match nameable with
                | [] -> return []
                | names ->
                    // With too many names, everything that could have one of them.
                    let texts =
                        if
                            names.Length <= limits.TextsPerCommand
                            && names |> List.sumBy String.length < 10_000
                        then
                            names
                        else
                            [ "Exists"; "<Import" ]

                    match! Git.filesContainingAnyCase source.Repo headSha texts with
                    | Ok paths -> return paths |> List.filter MsBuildScan.isMsBuild
                    | Error e ->
                        fail (List.head files).Change.Path $"cannot search the project files: {Git.describe e}"
                        return []
            }

        // Those that did not change themselves.
        let naming = naming |> List.filter (changedHead.ContainsKey >> not) |> HashSet

        if
            projectFiles.IsEmpty
            && naming.Count = 0
            && changedTests.IsEmpty
            && settingsFiles.IsEmpty
            && not (List.exists (hasEither MsBuildScan.isSolution) files)
        then
            return
                {
                    Files = files
                    Projects =
                        { (emptyChangeSet Settings.defaults).Projects with
                            EditorConfigs = editorConfigs
                        }
                    InHead = fun _ -> async.Return(fun _ -> failwith "no tests were removed")
                    Moves = fun _ -> async.Return Map.empty
                }
        else
            // ---- Solutions ----

            let baseSolutions = baseFiles |> List.filter MsBuildScan.isSolution
            let headSolutions = headFiles |> List.filter MsBuildScan.isSolution

            do!
                (baseSolutions |> List.filter (changedBase.ContainsKey >> not))
                @ (headSolutions |> List.filter (changedHead.ContainsKey >> not))
                |> readUnchanged

            let withContents changed paths =
                paths
                |> List.map (fun path -> path, contentsIn changed path |> Option.defaultValue NoContents)

            let solutionsBefore = withContents changedBase baseSolutions
            let solutionsAfter = withContents changedHead headSolutions

            // ---- Projects ----

            let headProjects = headFiles |> List.filter MsBuildScan.isMsBuild
            let headSet = HashSet headProjects

            let inBase, inHead =
                Solutions.solutionProjects solutionsBefore solutionsAfter newPath

            // ---- global.json ----

            let globalJson = "global.json"

            let allBefore, allAfter =
                let before, after = versions listed (files |> List.map (fun f -> f.Change, false))

                let deleted =
                    files
                    |> List.filter (fun f -> not (existsInHead f.Change))
                    |> List.map (fun f -> f.Change.Path)
                    |> HashSet

                before, after |> List.filter (deleted.Contains >> not)

            if List.contains globalJson allAfter && not (changedHead.ContainsKey globalJson) then
                do! readUnchanged [ globalJson ]

            let sdksIn changed paths =
                match
                    (if List.contains globalJson paths then
                         contentsIn changed globalJson
                     else
                         None)
                with
                | Some(TestSettings(_, sdks)) -> sdks
                | _ -> Map.empty

            let sdksBefore = sdksIn changedBase allBefore
            let sdksAfter = sdksIn changedHead allAfter

            let hasAny (comparer: StringComparer) (paths: string list) =
                let all =
                    lazy
                        (let all = HashSet(paths, comparer)

                         for path in paths do
                             let mutable slash = path.LastIndexOf '/'

                             // The directories above one that is known are known too.
                             while slash > 0 && all.Add(path.Substring(0, slash)) do
                                 slash <- path.LastIndexOf('/', slash - 1)

                         all)

                fun (path: string) -> all.Value.Contains(path.TrimEnd '/')

            let baseVersion: Compilation.Version =
                {
                    Files = baseFiles |> List.filter MsBuildScan.isMsBuild
                    Read = contentsIn changedBase
                    Solutions = inBase
                    Exists = hasAny StringComparer.OrdinalIgnoreCase allBefore
                    ExistsExactly = hasAny StringComparer.Ordinal allBefore
                    IsChanged = fun _ -> false
                    Sdks = sdksBefore
                    MaxWork = limits.ProjectWork
                }

            let headVersion: Compilation.Version =
                {
                    Files = headProjects
                    Read = contentsIn changedHead
                    Solutions = inHead
                    Exists = hasAny StringComparer.OrdinalIgnoreCase allAfter
                    ExistsExactly = hasAny StringComparer.Ordinal allAfter
                    IsChanged = changedHead.ContainsKey
                    Sdks = sdksAfter
                    MaxWork = limits.ProjectWork
                }

            let baseSet = HashSet baseVersion.Files

            // A project that says nothing about its files counts as compiling them, but not when it is new
            // or said something before.
            let isLenient path = Compilation.isHollow baseVersion path

            let isLenientInHead path =
                let before =
                    match renamedFrom.TryGetValue path with
                    | true, old -> old
                    | _ -> path

                baseSet.Contains before
                && isLenient before
                && Compilation.isHollow headVersion path

            /// Reads what is needed to answer questions about these projects.
            let load (inBase: string list) (inHead: string list) =
                let inBase, inHead = List.distinct inBase, List.distinct inHead

                let rec round () =
                    async {
                        let before = Compilation.Projects(baseVersion, isLenient)
                        let after = Compilation.Projects(headVersion, isLenientInHead)

                        match
                            List.collect before.Missing inBase @ List.collect after.Missing inHead
                            |> List.distinct
                        with
                        | [] ->
                            // So that files they include from elsewhere are known.
                            inBase |> List.iter (before.Evaluation >> ignore)
                            inHead |> List.iter (after.Evaluation >> ignore)
                            return before, after, Compilation.Comparer(before, after, newPath)
                        | missing ->
                            do! readUnchanged missing
                            return! round ()
                    }

                round ()

            let added =
                projectFiles
                |> List.filter (fun f -> not (existsInBase f.Change) && MsBuildScan.isProject f.Change.Path)
                |> List.map (fun f -> f.Change.Path)

            let changedProjects =
                projectFiles
                |> List.filter (fun f -> existsInBase f.Change && MsBuildScan.isProject (oldPath f.Change))
                |> List.map (fun f -> oldPath f.Change)

            let changedShared =
                projectFiles
                |> List.filter (fun f ->
                    not (hasEither MsBuildScan.isProject f || hasEither MsBuildScan.isForSolution f))

            let leftSolutions =
                match inBase, inHead with
                | Some before, Some after ->
                    baseVersion.Files
                    |> List.filter (fun p -> before.Contains p && not (after.Contains(newPath p)))
                | _ -> []

            let testProjects =
                if changedShared.IsEmpty && naming.Count = 0 && sdksBefore = sdksAfter then
                    []
                else
                    baseVersion.Files
                    |> List.filter (fun p -> MsBuildScan.isProject p && isTestFile p)

            let above (version: Compilation.Version) (paths: string list) =
                let projects = Compilation.Projects(version, isLenient)
                paths |> List.collect projects.Above |> List.distinct

            let testsBefore =
                changedTests
                |> List.filter (fun f -> existsInBase f.Change)
                |> List.map (fun f -> oldPath f.Change)

            let testsAfter =
                changedTests
                |> List.filter (fun f -> existsInHead f.Change && Compilation.isSource f.Change.Path)
                |> List.map (fun f -> f.Change.Path)

            let wantedBefore =
                changedProjects @ leftSolutions @ testProjects @ above baseVersion testsBefore

            let wantedAfter =
                (wantedBefore |> List.map newPath |> List.filter headSet.Contains)
                @ added
                @ above headVersion testsAfter
                |> List.distinct

            let! before, after, _ = load wantedBefore wantedAfter

            let hasTestProject =
                lazy
                    (headVersion.Files
                     |> List.exists (fun p -> MsBuildScan.isProject p && isTestFile p))

            // The projects that a changed `Directory.Build.props`, or another imported file, applies to.
            let governed =
                changedShared
                |> List.collect (fun shared ->
                    let projects =
                        testProjects
                        |> List.filter (fun p ->
                            (before.FilesOf p).Contains(oldPath shared.Change)
                            || (headSet.Contains(newPath p)
                                && (after.FilesOf(newPath p)).Contains shared.Change.Path))

                    if projects.IsEmpty && not testProjects.IsEmpty then
                        match TestRunners.newDecisions shared with
                        | [] -> ()
                        | _ ->
                            let path = shared.Change.Path

                            let message =
                                "changes which source files are compiled or which tests run, but no test project was found that imports it"

                            // It may be the file that a test project imports by a computed path.
                            if
                                testProjects
                                |> List.exists (fun p ->
                                    headSet.Contains(newPath p) && after.MayImport(newPath p, path))
                            then
                                fail path message
                            elif not (TestRunners.isFoundByDirectory path) then
                                warn path message

                    projects)

            // ---- Unchanged test files ----

            /// Projects to which something applies that names a changed file, or that use another SDK.
            let mentioning =
                testProjects
                |> List.filter (fun p -> sdksBefore <> sdksAfter || (before.FilesOf p).Overlaps naming)

            let affected =
                changedProjects @ governed @ leftSolutions @ mentioning |> List.distinct

            let isAffected = HashSet affected

            let candidates =
                if affected.IsEmpty then
                    []
                else
                    sources
                    |> List.filter (fun path ->
                        (isTestFile path && before.Above path |> List.exists isAffected.Contains)
                        || before.Includers path
                           |> List.exists (fun p -> isAffected.Contains p && (isTestFile path || isTestFile p)))

            let wantedBefore = wantedBefore @ above baseVersion candidates
            let wantedAfter = wantedAfter @ above headVersion candidates
            let! before, after, comparer = load wantedBefore wantedAfter

            if after.HasTooMuch && not wantedAfter.IsEmpty then
                (if isRelevant then fail else warn)
                    (if isRelevant then firstRelevant else wantedAfter.Head)
                    "the project files say too much to look at all of it, so it is not known which tests run"

            for project in affected do
                if isTestFile project && headSet.Contains(newPath project) then
                    for remark in comparer.Remarks(project, newPath project) do
                        warn (newPath project) remark

            /// The tests that the change can keep from being compiled by their `#if`, and why.
            let lostBySymbols (was: Compilation.Membership) (is: Compilation.Membership) (tests: TestInfo list) =
                match comparer.Loses(was.Project, is.Project) with
                | Some(isLost, _) -> tests |> List.filter (fun t -> t.Condition <> "" && isLost t.Condition)
                | None -> []

            let symbolReason (was: Compilation.Membership) (is: Compilation.Membership) =
                match comparer.Loses(was.Project, is.Project) with
                | Some(_, (_ :: _ as gone)) ->
                    let shown = gone |> Seq.truncate 5 |> String.concat ", "
                    $"{is.Project} does not define all symbols as before: {Scanning.truncate Scanning.maxExcerpt shown}"
                | _ -> $"{is.Project} defines other symbols than before"

            let places =
                candidates |> List.map (fun path -> path, before.Of path, after.Of path)

            let worse =
                places
                |> List.choose (fun (path, was, is) ->
                    comparer.Worse(true, was, is)
                    |> Option.map (fun change -> path, was, is, change, false))

            // Only files with `#if` can have tests for some symbols.
            let! conditional =
                async {
                    match
                        places
                        |> List.filter (fun (_, was, is) ->
                            was.Home <> NoProject && (comparer.Loses(was.Project, is.Project)).IsSome)
                    with
                    | [] -> return []
                    | places ->
                        let! found = Git.filesContaining source.Repo headSha false [ "#if" ]

                        let mayHave =
                            match found with
                            | Ok paths -> (HashSet paths).Contains
                            | Error _ -> fun _ -> true

                        let isWorse = worse |> List.map (fun (path, _, _, _, _) -> path) |> HashSet

                        return
                            places
                            |> List.filter (fun (path, _, _) -> not (isWorse.Contains path) && mayHave path)
                            |> List.map (fun (path, was, is) ->
                                let change: Compilation.Change =
                                    {
                                        Reason = symbolReason was is
                                        IsCertain = false
                                    }

                                path, was, is, change, true)
                }

            let worse = worse @ conditional

            let readAffected
                (
                    path: string,
                    was: Compilation.Membership,
                    is: Compilation.Membership,
                    change: Compilation.Change,
                    isBySymbols: bool
                ) =
                async {
                    let! scan =
                        if watch.Elapsed < limits.Time then
                            scanUnchanged path
                        else
                            async.Return(skipped "it took too long")

                    let scan =
                        if isBySymbols then
                            { scan with
                                Tests = lostBySymbols was is scan.Tests
                            }
                        else
                            scan

                    let reason =
                        if is.Project <> was.Project && not (headSet.Contains(newPath was.Project)) then
                            $"{was.Project} was deleted or moved away"
                        else
                            change.Reason

                    if scan.Tests.IsEmpty && scan.Skipped.IsNone && scan.Invalid.IsNone then
                        return None
                    else
                        return
                            Some
                                {
                                    File =
                                        {
                                            Change =
                                                {
                                                    Path = path
                                                    Status = Diff.Modified
                                                    AddedLines = Set.empty
                                                    RemovedLines = Set.empty
                                                    IsBinary = false
                                                }
                                            Base = Compilation.stamp was scan
                                            Head = Compilation.stamp is scan
                                            IsTestFile = true
                                            NotRun = None
                                        }
                                    Project = was.Project
                                    Reason = reason
                                    IsCertain = change.IsCertain
                                }
                }

            let! affectedFiles =
                Async.Parallel(worse |> List.truncate limits.Files |> List.map readAffected, parallelism)

            if worse.Length > limits.Files then
                let path, _, _, _, _ = worse[limits.Files]
                fail path $"more than {limits.Files} unchanged test files do not run as before; not all were read"

            // ---- The changed files ----

            let place (file: ChangedFile) =
                let old, now = oldPath file.Change, file.Change.Path

                let was =
                    if existsInBase file.Change && Compilation.isSource old then
                        Some(before.Of old)
                    else
                        None

                let is =
                    if existsInHead file.Change && Compilation.isSource now then
                        Some(after.Of now)
                    else
                        None

                let stamp membership scan =
                    match membership with
                    | Some m -> Compilation.stamp m scan
                    | None -> scan

                let mayHaveTests =
                    not file.Base.Tests.IsEmpty
                    || file.Base.Skipped.IsSome
                    || file.Base.Invalid.IsSome

                let notRun =
                    match was, is with
                    | Some was, Some is when file.IsTestFile ->
                        // Tests that moved to another project are reported for that project.
                        let isSameProject = newPath was.Project = is.Project

                        match comparer.Worse(isSameProject, was, is) with
                        | Some change when is.Home < was.Home ->
                            if mayHaveTests || is.Project = "" then
                                Some change.Reason
                            else
                                None
                        | Some change when mayHaveTests && not change.IsCertain ->
                            Some $"nothing shows that they run: {change.Reason}"
                        | _ when isSameProject && not (lostBySymbols was is file.Base.Tests).IsEmpty ->
                            Some(symbolReason was is)
                        | _ -> None
                    | _ -> None

                { file with
                    Base = stamp was file.Base
                    Head = stamp is file.Head
                    NotRun = notRun
                }

            let toPlace = HashSet(changedTests |> List.map (fun f -> f.Change.Path))

            let placed =
                files
                |> List.map (fun f -> if toPlace.Contains f.Change.Path then place f else f)

            // ---- What else is worth saying ----

            let nameSome (names: string list) =
                names
                |> List.truncate 3
                |> List.map (Scanning.truncate Scanning.maxExcerpt)
                |> String.concat ", "

            if hasTestProject.Value then
                /// Whether settings are used: by where they are, or because a file that is not text names them.
                let searches = ref 0

                let isUsed (path: string) =
                    async {
                        searches.Value <- searches.Value + 1

                        if
                            searches.Value > maxSettingsSearches
                            || isTestFile path
                            || path.Equals(".runsettings", StringComparison.OrdinalIgnoreCase)
                        then
                            return true
                        else
                            match! Git.filesContainingAnyCase source.Repo headSha [ nameOf path ] with
                            | Error _ -> return true
                            | Ok paths ->
                                return
                                    paths
                                    |> List.exists (fun other ->
                                        other <> path
                                        && not (other.EndsWith(".md", StringComparison.OrdinalIgnoreCase)))
                    }

                for file in settingsFiles do
                    let path = file.Change.Path

                    match file.Base.Contents, file.Head.Contents with
                    // It could not be read, which is an error of its own.
                    | _ when file.Head.Skipped.IsSome -> ()
                    | was, is when hasEither MsBuildScan.isRunSettings file ->
                        match TestRunners.changedSettings was is with
                        | [] -> warn path "changes settings for running tests"
                        | changed ->
                            let message =
                                $"changes settings of which it is not known what they do to the tests: {nameSome changed}"

                            let! isUsed = isUsed path
                            (if isUsed then fail else warn) path message
                    | was, is when hasEither MsBuildScan.isFilter file ->
                        let projectsOf contents =
                            match contents with
                            | Filter projects -> projects
                            | _ -> []

                        // What is there instead, when the file itself is gone.
                        let replacements =
                            files
                            |> List.filter (fun f -> not (existsInBase f.Change) && MsBuildScan.isFilter f.Change.Path)

                        let now =
                            if existsInHead file.Change then
                                projectsOf is
                            else
                                replacements |> List.collect (fun f -> projectsOf f.Head.Contents)

                        let lost =
                            projectsOf was
                            |> List.map (fun p -> newPath (before.Find p |> Option.defaultValue p))
                            |> List.filter (fun p ->
                                isTestFile p
                                && headSet.Contains p
                                && not (now |> List.exists (fun n -> n.Equals(p, StringComparison.OrdinalIgnoreCase))))

                        if not (existsInHead file.Change) && replacements.IsEmpty then
                            // What asks for it fails.
                            warn path "solution filter deleted"
                        elif not lost.IsEmpty then
                            fail path $"the solution filter does not have these test projects any more: {nameSome lost}"
                        elif not (existsInBase file.Change) then
                            warn path "new solution filter, which chooses the tests that run where it is used"
                    | was, is when hasEither MsBuildScan.isGlobalJson file ->
                        let settings contents =
                            match contents with
                            | TestSettings(settings, _) -> settings
                            | _ -> ""

                        if settings was <> settings is then
                            fail path "changes how dotnet test runs tests"
                    | _ ->
                        match TestRunners.newDecisions file with
                        | [] -> warn path "changes how everything is built, which is not checked"
                        | decisions -> fail path $"changes which tests are compiled or run: {nameSome decisions}"

            let newSolutions =
                solutionsAfter
                |> List.filter (fun (path, _) -> not (baseSolutions |> List.exists (fun old -> newPath old = path)))

            for path, contents in solutionsBefore do
                let same = solutionsAfter |> List.filter (fun (after, _) -> after = newPath path)

                // A new one can stand for one that is gone.
                for after in (if same.IsEmpty then newSolutions else same) do
                    match contents, after with
                    | Solution was, (now, Solution is) ->
                        let current = Dictionary<string, SolutionProject> StringComparer.OrdinalIgnoreCase

                        for project in is do
                            current[project.Path] <- project

                        for old in was do
                            let project = before.Find old.Path |> Option.defaultValue old.Path
                            let path = newPath project

                            if isTestFile project && headSet.Contains path then
                                match current.TryGetValue path with
                                | true, project ->
                                    match Solutions.lostConfigurations old project with
                                    | [] -> ()
                                    | lost -> fail now $"no longer builds the test project {path} in {nameSome lost}"
                                | _ when not same.IsEmpty && inHead |> Option.exists (fun all -> all.Contains path) ->
                                    fail
                                        now
                                        $"test project removed from this solution, but still in another one: {path}"
                                | _ -> ()
                    | _ -> ()

            if inBase.IsSome && inHead.IsNone then
                for path in baseSolutions do
                    fail (newPath path) "the repository has no solution any more, so it is not known which tests run"

            let isAdded = HashSet added

            /// What to say when tests move between two projects; None when there is nothing special about it.
            let remark (comparer: Compilation.Comparer) (was: string) (is: string) =
                let isInSolution = inHead |> Option.forall (fun all -> all.Contains is)

                // The same project in another place.
                let isMoved =
                    not (headSet.Contains(newPath was))
                    && isAdded.Contains is
                    && nameOf was = nameOf is

                match comparer.Doubts(was, is) with
                | _ when newPath was = is -> None
                | first :: _ -> Some(Findings.Severity.Error, $"which is not shown to run them, because it {first}")
                | [] when not isInSolution -> Some(Findings.Severity.Warning, "which is in no solution")
                | [] when not (isAdded.Contains is) || isMoved -> None
                | [] when not (comparer.HasRunner is) ->
                    Some(Findings.Severity.Warning, "which is new and refers to no test runner that is known")
                | [] when inHead.IsNone ->
                    Some(Findings.Severity.Warning, "which is new, and no solution shows whether it is run")
                | [] -> Some(Findings.Severity.Note, "which is new in this change")

            // ---- Files around the changed project files ----

            let surrounding =
                [
                    for file in projectFiles do
                        for directory in Compilation.directoriesAbove file.Change.Path do
                            for name in [ "Directory.Build.props"; "Directory.Build.targets" ] do
                                yield! after.Find(directory + name) |> Option.toList
                ]
                |> List.distinct
                |> List.filter (changedHead.ContainsKey >> not)

            do! readUnchanged surrounding

            return
                {
                    Files = placed
                    Projects =
                        {
                            Affected = affectedFiles |> Seq.choose id |> List.ofSeq
                            Moves = Map.empty
                            Notes = notes |> Seq.distinct |> List.ofSeq
                            Surrounding =
                                [
                                    for path in surrounding do
                                        match unchanged.TryGetValue path with
                                        | true, MsBuild scan -> path, scan
                                        | _ -> ()
                                ]
                            EditorConfigs = editorConfigs
                        }
                    InHead =
                        fun paths ->
                            async {
                                let! _, after, _ = load [] (wantedAfter @ above headVersion paths)
                                return after.Of
                            }
                    Moves =
                        fun pairs ->
                            async {
                                let! _, after, comparer =
                                    load (wantedBefore @ List.map fst pairs) (wantedAfter @ List.map snd pairs)

                                return
                                    pairs
                                    |> List.choose (fun (was, is) ->
                                        match remark comparer was is with
                                        | Some(Findings.Severity.Error, _) as found -> found
                                        | _ when after.HasTooMuch && newPath was <> is ->
                                            Some(
                                                Findings.Severity.Error,
                                                "which is not shown to run them, because the project files say too much to look at all of it"
                                            )
                                        | found -> found
                                        |> Option.map (fun r -> (was, is), r))
                                    |> Map.ofList
                            }
                }
    }

/// Reads and scans both versions of one changed file. `maxLines` is how many lines are counted in an
/// untracked file that is not scanned.
let private load
    (maxLines: int)
    (timeouts: int ref)
    (options: VersionOptions)
    (scannerFor: ScanOptions -> string -> Scanner option)
    (source: Source)
    (baseSha: string)
    (headSha: string option)
    (change: Diff.FileChange, isUntracked: bool)
    : Async<Result<ChangedFile, CollectError>> =
    async {
        let basePath =
            match change.Status with
            | _ when isUntracked -> None
            | Diff.Added -> None
            | Diff.Modified
            | Diff.Deleted -> Some change.Path
            | Diff.Renamed old -> Some old

        let baseScanner =
            basePath |> Option.bind (fun path -> scannerFor (options.Base path) path)

        let headScanner =
            match change.Status with
            | Diff.Deleted -> None
            | _ -> scannerFor (options.Head change.Path) change.Path

        let read (path: string) (sha: string option) =
            async {
                match repoPath path with
                | Error e -> return Error e
                | Ok p -> return! readVersion source sha p
            }

        let! baseContent =
            match baseScanner, basePath with
            | Some _, Some path -> read path (Some baseSha)
            | _ -> async.Return(Ok Missing)

        let! headContent =
            match headScanner with
            | Some _ -> read change.Path headSha
            | None -> async.Return(Ok Missing)

        match baseContent, headContent with
        | Error e, _
        | _, Error e -> return Error e
        | Ok baseContent, Ok headContent ->
            // Git gives no line numbers for untracked files or files it treats as binary (which
            // .gitattributes can make any file), and a file that was not scanned under its old name
            // is new to the rules. Every line counts as added then.
            let allLinesAdded =
                isUntracked
                || change.IsBinary
                || (basePath.IsSome && baseScanner.IsNone && headScanner.IsSome)

            let change =
                match headContent with
                | Content text when allLinesAdded ->
                    let lineCount = List.length (Text.splitLines text)

                    { change with
                        AddedLines = Set.ofSeq (seq { 1..lineCount })
                    }
                // Not scanned, but its lines count for the size of the change.
                | Missing when isUntracked ->
                    { change with
                        AddedLines = Set.ofSeq (seq { 1 .. countLines source.Repo maxLines change.Path })
                    }
                | _ -> change

            let scan (scanner: Scanner option) path content =
                match scanner with
                | Some scanner -> scanContent timeouts scanner path content
                | None -> emptyScan

            return
                Ok
                    {
                        Change = change
                        Base = scan baseScanner (Option.defaultValue change.Path basePath) baseContent
                        Head = scan headScanner change.Path headContent
                        IsTestFile = (options.Base(Option.defaultValue change.Path basePath)).IsTestFile
                        NotRun = None
                    }
    }

let private untracked (path: RepoPath) : Diff.FileChange =
    {
        Path = path.Value
        Status = Diff.Added
        AddedLines = Set.empty
        RemovedLines = Set.empty
        IsBinary = false
    }

/// `run` with other limits for the search in unchanged files.
let internal runWith
    (limits: SearchLimits)
    (settings: Settings)
    (scannerFor: ScanOptions -> string -> Scanner option)
    (repo: Git.Repo)
    (since: string)
    (head: string option)
    : Async<Result<ChangeSet, CollectError>> =
    let orGit (result: Async<Result<'T, Git.GitError>>) =
        async {
            let! r = result
            return Result.mapError Git r
        }

    async {
        let! headSha =
            match head with
            | None -> async.Return(Ok None)
            | Some ref ->
                async {
                    let! sha = orGit (Git.resolveCommit repo ref)
                    return Result.map Some sha
                }

        let! baseSha = orGit (Git.mergeBase repo since (Option.defaultValue "HEAD" head))

        match headSha, baseSha with
        | Error e, _
        | _, Error e -> return Error e
        | Ok headSha, Ok baseSha ->
            let! diff = orGit (Git.unifiedDiff repo baseSha headSha [])

            let! hidden =
                if headSha.IsSome then
                    async.Return(Ok [])
                else
                    orGit (Git.hiddenFiles repo)

            let! untrackedPaths =
                if headSha.IsSome then
                    async.Return(Ok [])
                else
                    orGit (Git.untrackedFiles repo)

            let! listed = orGit (Git.listFiles repo headSha)

            let diff =
                hidden
                |> Result.bind (function
                    | [] -> diff
                    | first :: _ as all -> Error(HiddenFiles(all.Length, first)))

            match diff |> Result.bind (Diff.parse >> Result.mapError InvalidDiff), untrackedPaths, listed with
            | Error e, _, _
            | _, Error e, _
            | _, _, Error e -> return Error e
            | Ok tracked, Ok untrackedPaths, Ok listed ->
                let files =
                    (tracked |> List.map (fun c -> c, false))
                    @ (untrackedPaths |> List.map (fun p -> untracked p, true))

                // The index can list files that are not on disk.
                let projects =
                    listed
                    |> List.filter (fun path ->
                        (MsBuildScan.isMsBuild path
                         || MsBuildScan.isSolution path
                         || EditorConfigScan.isConfig path)
                        && (headSha.IsSome || File.Exists(Path.Combine(repo.Root, path))))

                let baseFiles, headFiles = versions projects files

                let tooDeep =
                    Seq.append baseFiles headFiles
                    |> Seq.filter isProjectFile
                    |> Seq.append (files |> Seq.map (fun (change, _) -> change.Path))
                    |> Seq.tryFind (Globs.isWithinLimits >> not)

                if files.Length > maxFiles then
                    return Error(TooManyFiles files.Length)
                elif tooDeep.IsSome then
                    return Error(PathTooDeep tooDeep.Value)
                else
                    use blobs = new Git.BlobReader(repo)
                    let source = { Repo = repo; Blobs = blobs }
                    let timeouts = ref 0

                    let options = prepare settings baseFiles headFiles

                    let! loaded =
                        Async.Parallel(
                            files
                            |> List.map (
                                load (settings.MaxChangedLines + 1) timeouts options scannerFor source baseSha headSha
                            ),
                            parallelism
                        )

                    let failure =
                        loaded
                        |> Array.tryPick (function
                            | Error e -> Some e
                            | Ok _ -> None)

                    match failure with
                    | Some e -> return Error e
                    | None ->
                        let files = loaded |> Array.choose Result.toOption |> List.ofArray

                        let changedPaths = files |> List.map (fun f -> f.Change.Path) |> HashSet

                        let sources =
                            listed
                            |> List.filter (fun path -> Compilation.isSource path && not (changedPaths.Contains path))

                        let! placed =
                            placeTests
                                limits
                                timeouts
                                options
                                scannerFor
                                source
                                headSha
                                baseFiles
                                headFiles
                                listed
                                sources
                                files

                        let withTests =
                            placed.Files @ (placed.Projects.Affected |> List.map (fun a -> a.File))

                        let! unchanged =
                            searchUnchanged
                                limits
                                timeouts
                                options.Head
                                scannerFor
                                source
                                headSha
                                placed.InHead
                                withTests

                        let! moves = placed.Moves(TestRules.projectsOfMoves withTests unchanged)

                        return
                            Ok
                                {
                                    BaseSha = baseSha
                                    HeadSha = headSha
                                    Files = placed.Files
                                    Unchanged = unchanged
                                    Projects = { placed.Projects with Moves = moves }
                                    Settings = settings
                                }
    }

/// Reads the change between the merge-base of `since` and the head, and the head: the commit
/// `head`, or HEAD plus the working tree (with untracked files) when None. Files for which
/// `scannerFor` returns None are listed without occurrences.
let run
    (settings: Settings)
    (scannerFor: ScanOptions -> string -> Scanner option)
    (repo: Git.Repo)
    (since: string)
    (head: string option)
    : Async<Result<ChangeSet, CollectError>> =
    runWith defaultLimits settings scannerFor repo since head
