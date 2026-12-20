/// Temporary git repositories for tests (00 §11). Independent of the machine's global git
/// config for identity and line endings; every git call uses the hardened runner.
module AgentGates.TestSupport.FixtureRepo

open System
open System.IO
open AgentGates.Core

let private orFail (what: string) (result: Result<'T, Git.GitError>) : 'T =
    match result with
    | Ok v -> v
    | Error e -> failwithf "%s: %s" what (Git.describe e)

/// Deletes a directory tree, clearing read-only attributes (git object files) first.
let deleteTree (dir: string) =
    if Directory.Exists dir then
        for f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories) do
            try
                File.SetAttributes(f, FileAttributes.Normal)
            with _ ->
                ()

        Directory.Delete(dir, true)

/// Deletes a directory tree, retrying for up to 10 s while files are still in use (on Windows a
/// killed process releases its working directory and files a moment after it exits).
let deleteTreeWithRetry (dir: string) =
    let deadline = DateTime.UtcNow.AddSeconds 10.0

    let rec attempt () =
        try
            deleteTree dir
        with
        | :? IOException
        | :? UnauthorizedAccessException when DateTime.UtcNow < deadline ->
            Threading.Thread.Sleep 200
            attempt ()

    attempt ()

/// A new temporary directory under the system temp path.
let tempDirectory (prefix: string) =
    let dir = Path.Combine(Path.GetTempPath(), $"{prefix}-{Guid.NewGuid():N}")

    Directory.CreateDirectory dir |> ignore
    Path.GetFullPath dir

/// Lets the thread pool start threads at once. Tests block a pool thread while they wait for a
/// process, and the pool adds threads slowly: without this, parallel tests mostly wait for a thread.
let allowBlockingTests () =
    let _, completionPort = Threading.ThreadPool.GetMinThreads()
    Threading.ThreadPool.SetMinThreads(64, max 64 completionPort) |> ignore

/// Creates a directory link. Uses a symbolic link; on Windows without the privilege to create
/// one, falls back to a junction, which is the reparse point any user can create.
let createDirectoryLink (link: string) (target: string) =
    try
        Directory.CreateSymbolicLink(link, target) |> ignore
    with
    | :? UnauthorizedAccessException
    | :? IOException when OperatingSystem.IsWindows() ->
        let psi =
            Diagnostics.ProcessStartInfo("cmd.exe", UseShellExecute = false, CreateNoWindow = true)

        for a in [ "/c"; "mklink"; "/J"; link; target ] do
            psi.ArgumentList.Add a

        use p = Diagnostics.Process.Start psi
        p.WaitForExit()

        if p.ExitCode <> 0 then
            failwith "could not create a junction"

/// Removes a directory link (symlink or junction) without touching its target, dangling or not.
let deleteLink (link: string) =
    if OperatingSystem.IsWindows() then
        Directory.Delete link
    else
        File.Delete link

/// Without maintenance: a commit starts it in the background, where it changes files while they are copied.
let private settings =
    "[user]\n\tname = Fixture\n\temail = fixture@example.invalid\n[commit]\n\tgpgsign = false\n[core]\n\tautocrlf = false\n\tsafecrlf = false\n[maintenance]\n\tauto = false\n[gc]\n\tauto = 0\n"

/// All files and directories below a directory, with relative paths.
let private contentsOf (root: string) : (string * byte array) list * string list =
    let all = SearchOption.AllDirectories

    [
        for file in Directory.GetFiles(root, "*", all) do
            // Examples of hooks are not needed.
            if not (file.EndsWith(".sample", StringComparison.Ordinal)) then
                Path.GetRelativePath(root, file), File.ReadAllBytes file
    ],
    [
        for directory in Directory.GetDirectories(root, "*", all) -> Path.GetRelativePath(root, directory)
    ]

let private writeContents (root: string) (files: (string * byte array) list, directories: string list) =
    for directory in directories do
        Directory.CreateDirectory(Path.Combine(root, directory)) |> ignore

    for file, contents in files do
        File.WriteAllBytes(Path.Combine(root, file), contents)

/// The files of an empty repository, made by git once. A copy of them saves a git process for each test.
let private emptyRepository: Lazy<(string * byte array) list * string list> =
    lazy
        (let root = tempDirectory "agent-gates-template"

         try
             Git.execIn root [ "init"; "-q"; "-b"; "main" ]
             |> Async.RunSynchronously
             |> orFail "git init"
             |> ignore

             // Written directly, to save a git process per setting.
             File.AppendAllText(Path.Combine(root, ".git", "config"), settings)
             contentsOf root
         finally
             deleteTreeWithRetry root)

/// Repositories with one commit, by the files in it.
let private committed =
    Collections.Concurrent.ConcurrentDictionary<string, Lazy<(string * byte array) list * string list>>()

/// A temporary git repository with `main` as the initial branch. Dispose to delete it.
type FixtureRepo private (root: string) =
    /// Creates an empty repository.
    static member Create() =
        let root = tempDirectory "agent-gates-fixture"

        writeContents root emptyRepository.Value
        new FixtureRepo(Paths.canonicalRoot root)

    /// A repository with one commit of these files, of which later ones replace earlier ones. Git makes it
    /// once for each set of files; after that it is copied, which saves two processes for each test.
    static member CreateFrom(files: (string * string) list) =
        let files = files |> List.rev |> List.distinctBy fst |> List.sortBy fst

        let key =
            files
            |> List.collect (fun (path, text) -> [ path; string text.Length; text ])
            |> String.concat "\000"

        let make () =
            use repo = FixtureRepo.Create()

            for path, text in files do
                repo.Write(path, text)

            repo.Commit "base" |> ignore
            contentsOf repo.Root

        let copy = committed.GetOrAdd(key, (fun _ -> lazy (make ()))).Value
        let root = tempDirectory "agent-gates-fixture"
        writeContents root copy
        new FixtureRepo(Paths.canonicalRoot root)

    /// The repository root (canonical).
    member _.Root = root

    /// Full path of a repository-relative path.
    member _.FullPath(path: string) =
        Path.Combine(root, path.Replace('/', Path.DirectorySeparatorChar))

    /// Writes a file (creating directories) with exactly this content (no newline translation).
    member this.Write(path: string, content: string) =
        let full = this.FullPath path
        Directory.CreateDirectory(Path.GetDirectoryName full) |> ignore
        File.WriteAllText(full, content)

    /// Deletes a file.
    member this.Delete(path: string) = File.Delete(this.FullPath path)

    /// Runs a hardened git command in the repository and returns stdout; fails the test on error.
    member _.Git(args: string list) =
        Git.execIn root args
        |> Async.RunSynchronously
        |> orFail (String.Join(" ", List.toArray args))

    /// Stages everything and commits; returns the new commit SHA.
    member this.Commit(message: string) =
        this.Git [ "add"; "-A" ] |> ignore
        this.Git [ "commit"; "-q"; "--allow-empty"; "-m"; message ] |> ignore

        // Read directly, to save a git process.
        let gitDirectory = Path.Combine(root, ".git")
        let head = File.ReadAllText(Path.Combine(gitDirectory, "HEAD")).Trim()
        let branch = Path.Combine(gitDirectory, head.Replace("ref: ", ""))

        if head.StartsWith("ref: ", StringComparison.Ordinal) && File.Exists branch then
            File.ReadAllText(branch).Trim()
        else
            (this.Git [ "rev-parse"; "HEAD" ]).Trim()

    /// Opens the repository through the hardened runner.
    member _.Open() =
        Git.openRepo root |> Async.RunSynchronously |> orFail "openRepo"

    interface IDisposable with
        member _.Dispose() =
            try
                deleteTree root
            with _ ->
                ()
