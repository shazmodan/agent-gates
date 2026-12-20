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

let private settings =
    "[user]\n\tname = Fixture\n\temail = fixture@example.invalid\n[commit]\n\tgpgsign = false\n[core]\n\tautocrlf = false\n\tsafecrlf = false\n"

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
         finally
             deleteTreeWithRetry root)

/// A temporary git repository with `main` as the initial branch. Dispose to delete it.
type FixtureRepo private (root: string) =
    /// Creates an empty repository.
    static member Create() =
        let root = tempDirectory "agent-gates-fixture"

        let files, directories = emptyRepository.Value

        for directory in directories do
            Directory.CreateDirectory(Path.Combine(root, directory)) |> ignore

        for file, contents in files do
            File.WriteAllBytes(Path.Combine(root, file), contents)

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
