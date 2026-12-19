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
    }

let internal defaultLimits: SearchLimits =
    {
        Files = 5_000
        Time = TimeSpan.FromSeconds 60.0
        Texts = 500
        TextsPerCommand = 100
        ManyFiles = 50
    }

/// Longest name searched for: a command line on Windows holds 32 767 characters.
let private maxSearchText = 200

/// Files read and scanned at the same time.
let private parallelism = 8

/// A human-readable description of a collect error.
let describe (error: CollectError) : string =
    match error with
    | Git e -> AgentGates.Core.Git.describe e
    | InvalidDiff reason -> $"could not read the diff: {Text.sanitizeForTerminal reason}"
    | TooManyFiles count -> $"{count} changed files; at most {maxFiles} can be analyzed"
    | PathTooDeep path ->
        let path = Text.sanitizeForTerminal (path.Substring(0, min 100 path.Length))
        $"path is too long or has too many directories to be analyzed: {path}…"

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

let private readCommitted (repo: Git.Repo) (sha: string) (path: RepoPath) : Async<Result<Content, CollectError>> =
    async {
        match! Git.showFile repo sha path with
        | Error(Git.GitProcess(Process.OutputLimitExceeded _)) -> return Ok tooLarge
        | Error e -> return Error(Git e)
        | Ok text when Encoding.UTF8.GetByteCount text > maxFileSize -> return Ok tooLarge
        | Ok text -> return Ok(ofText text)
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

let private readVersion (repo: Git.Repo) (sha: string option) (path: RepoPath) =
    match sha with
    | Some sha -> readCommitted repo sha path
    | None -> async { return Ok(readWorkingTree repo path) }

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
    (repo: Git.Repo)
    (headSha: string option)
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
                        match! Git.filesContaining repo headSha wholeWords some with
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

        if found.RemoveWhere(fun path -> not (Globs.isWithinLimits path)) > 0 then
            give "a path is too long or has too many directories"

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
                    match! readVersion repo headSha repoPath with
                    | Error e -> return [], Some(describe e)
                    | Ok content ->
                        let scan = scanContent timeouts scanner path content

                        return
                            scan.Tests
                            |> List.filter (fun t -> wanted.Contains(struct (t.Identity, t.Body))),
                            Option.orElse scan.Invalid scan.Skipped
                            |> Option.map (fun reason -> $"{path}: {reason}")
            }

        let! results =
            Async.Parallel(candidates |> List.truncate limits.Files |> List.map search, parallelism)

        results |> Seq.choose snd |> Seq.tryHead |> Option.iter give

        return
            {
                Tests = results |> Seq.collect fst |> List.ofSeq
                Incomplete = problem.Value
            }
    }

/// Reads and scans both versions of one changed file.
let private load
    (timeouts: int ref)
    (options: VersionOptions)
    (scannerFor: ScanOptions -> string -> Scanner option)
    (repo: Git.Repo)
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
                | Ok p -> return! readVersion repo sha p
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
                        LeftProjects =
                            baseScanner.IsSome
                            && headScanner.IsSome
                            && (options.Base(Option.defaultValue change.Path basePath)).IsInProject
                            && not (options.Head change.Path).IsInProject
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

            let! untrackedPaths =
                if headSha.IsSome then
                    async.Return(Ok [])
                else
                    orGit (Git.untrackedFiles repo)

            let! listed = orGit (Git.listFiles repo headSha)

            match diff |> Result.bind (Diff.parse >> Result.mapError InvalidDiff), untrackedPaths, listed with
            | Error e, _, _
            | _, Error e, _
            | _, _, Error e -> return Error e
            | Ok tracked, Ok untrackedPaths, Ok listed ->
                let files =
                    (tracked |> List.map (fun c -> c, false))
                    @ (untrackedPaths |> List.map (fun p -> untracked p, true))

                // Only the project files matter. The index can list files that are not on disk.
                let projects =
                    listed
                    |> List.filter (fun path ->
                        isProjectFile path
                        && (headSha.IsSome || File.Exists(Path.Combine(repo.Root, path))))

                let baseFiles, headFiles = versions projects files

                let tooDeep =
                    Seq.append baseFiles headFiles
                    |> Seq.append (files |> Seq.map (fun (change, _) -> change.Path))
                    |> Seq.tryFind (Globs.isWithinLimits >> not)

                if files.Length > maxFiles then
                    return Error(TooManyFiles files.Length)
                elif tooDeep.IsSome then
                    return Error(PathTooDeep tooDeep.Value)
                else
                    let timeouts = ref 0

                    let options = prepare settings baseFiles headFiles

                    let! loaded =
                        Async.Parallel(
                            files |> List.map (load timeouts options scannerFor repo baseSha headSha),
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

                        let! unchanged =
                            searchUnchanged limits timeouts options.Head scannerFor repo headSha files

                        return
                            Ok
                                {
                                    BaseSha = baseSha
                                    HeadSha = headSha
                                    Files = files
                                    Unchanged = unchanged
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
