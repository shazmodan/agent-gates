/// The temporary copy of the repository. Everything that runs code of the repository happens there.
module AgentGates.FsMutate.Workspace

open System
open System.IO
open System.Threading
open AgentGates.Core

/// Whether a path is in a directory of git, which can also be that of a submodule.
let private isGits (root: string) (path: string) =
    Path.GetRelativePath(root, path).Split([| '/'; '\\' |])
    |> Array.exists (fun part -> part.Equals(".git", StringComparison.OrdinalIgnoreCase))

/// Copies files. Links are followed only to files of the repository.
let private copyFiles (root: string) (files: string list) (target: string) (cancel: CancellationToken) =
    for file in files do
        cancel.ThrowIfCancellationRequested()

        match Paths.repoPath file |> Result.bind (Paths.resolveWithin root) with
        // A tracked file can be deleted, and a submodule is a directory.
        | Ok full when File.Exists full && not (isGits root (Paths.canonicalRoot full)) ->
            let copy = Path.Combine(target, file)
            Directory.CreateDirectory(Path.GetDirectoryName copy) |> ignore
            File.Copy(full, copy)

            // One that is read-only could not be changed or removed.
            if OperatingSystem.IsWindows() then
                File.SetAttributes(copy, FileAttributes.Normal)
            else
                File.SetUnixFileMode(copy, File.GetUnixFileMode copy ||| UnixFileMode.UserWrite)
        | Ok _
        | Error _ -> ()

/// Removes a copy. Programs can use its files for a moment after they ended.
let private remove (directory: string) =
    let rec attempt left =
        let isGone =
            try
                if Directory.Exists directory then
                    Directory.Delete(directory, true)

                true
            with
            | :? IOException
            | :? UnauthorizedAccessException -> false

        if not isGone && left > 0 then
            Thread.Sleep 200
            attempt (left - 1)

    attempt 25

/// Calls `work` with the directory of a copy of what git knows or would add. The copy is removed afterwards, also when
/// the run is cancelled or this program has to end. With `keep` it stays.
let withCopy (repo: Git.Repo) (keep: bool) (work: string -> Async<Result<'a, string>>) : Async<Result<'a, string>> =
    async {
        let! cancel = Async.CancellationToken
        let! tracked = Git.listFiles repo None
        let! untracked = Git.untrackedFiles repo

        match tracked, untracked with
        | Error e, _
        | _, Error e -> return Error(Git.describe e)
        | Ok tracked, Ok untracked ->
            let files = tracked @ (untracked |> List.map _.Value) |> List.distinct
            // Only this user can look into it.
            let directory = Directory.CreateTempSubdirectory("fsmutate-").FullName

            let atExit =
                EventHandler(fun _ _ ->
                    if not keep then
                        remove directory)

            AppDomain.CurrentDomain.ProcessExit.AddHandler atExit

            try
                copyFiles (Git.repoRoot repo) files directory cancel
                // The real path: that is the one in the messages of the compiler.
                return! work (Paths.canonicalRoot directory)
            finally
                AppDomain.CurrentDomain.ProcessExit.RemoveHandler atExit

                if not keep then
                    remove directory
    }
