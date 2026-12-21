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

        // Without links: on Linux and macOS one that leads to nothing exists, and its length is its own.
        match
            Paths.repoPath file
            |> Result.bind (Paths.resolveWithin root)
            |> Result.map Paths.canonicalRoot
        with
        // A tracked file can be deleted, and a submodule is a directory.
        | Ok full when File.Exists full && not (isGits root full) ->
            let copy = Path.Combine(target, file)
            Directory.CreateDirectory(Path.GetDirectoryName copy) |> ignore

            // Also the length of what is no ordinary file, such as a pipe, which would wait for ever when it is read.
            if FileInfo(full).Length = 0L then
                File.WriteAllBytes(copy, [||])
            else
                File.Copy(full, copy)

            // One that is read-only could not be changed or removed.
            if OperatingSystem.IsWindows() then
                File.SetAttributes(copy, FileAttributes.Normal)
            else
                File.SetUnixFileMode(copy, File.GetUnixFileMode copy ||| UnixFileMode.UserWrite)
        | Ok _
        | Error _ -> ()

/// Copies that are removed after the run. Those that the user keeps have another name.
let private copyPrefix = "run-"

/// How often it is tried to remove a copy.
let private attempts = 25

let private isLink (directory: string) =
    not (isNull (DirectoryInfo directory).LinkTarget)

/// Lets files that are read-only be removed. Links are left alone.
let private makeWritable (directory: string) =
    if OperatingSystem.IsWindows() then
        let options =
            EnumerationOptions(
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = true
            )

        for file in Directory.EnumerateFiles(directory, "*", options) do
            File.SetAttributes(file, FileAttributes.Normal)

/// Removes a copy, and says whether it is gone. Programs can use its files for a moment after they ended.
let private remove (directory: string) : bool =
    let rec attempt left =
        let isGone =
            try
                if Directory.Exists directory then
                    if left < attempts && not (isLink directory) then
                        makeWritable directory

                    Directory.Delete(directory, true)

                true
            with
            | :? IOException
            | :? UnauthorizedAccessException -> false

        if isGone || left = 0 then
            isGone
        else
            Thread.Sleep 200
            attempt (left - 1)

    attempt attempts

let private lockSuffix = ".lock"

/// Holds the lock of a copy: as long as the file is open, a run uses the copy. None when another one does.
let private tryLock (directory: string) : FileStream option =
    try
        Some(
            new FileStream(
                directory + lockSuffix,
                FileMode.OpenOrCreate,
                FileAccess.ReadWrite,
                FileShare.None,
                1,
                FileOptions.DeleteOnClose
            )
        )
    with
    | :? IOException
    | :? UnauthorizedAccessException -> None

/// Removes the copies of runs that ended without doing it, such as one that was killed.
let private removeLeftovers (parent: string) =
    for directory in Directory.GetDirectories(parent, copyPrefix + "*") do
        match tryLock directory with
        | None -> ()
        | Some held ->
            use _ = held

            // A copy is never a link, so something else made it.
            if not (isLink directory) then
                remove directory |> ignore

    // On Linux and macOS, the lock of a run that was killed stays. It is removed when it is closed here.
    for file in Directory.GetFiles(parent, copyPrefix + "*" + lockSuffix) do
        let directory = file.Substring(0, file.Length - lockSuffix.Length)

        if not (Directory.Exists directory) then
            tryLock directory |> Option.iter _.Dispose()

/// Calls `work` with the directory of a copy of what git knows or would add, in a directory of the user. The copy is
/// removed afterwards, also when the run is cancelled or this program has to end. With `keep` it stays. `warn` gets
/// what the user should know.
let withCopy
    (parent: string)
    (warn: string -> unit)
    (keep: bool)
    (repo: Git.Repo)
    (work: string -> Async<Result<'a, string>>)
    : Async<Result<'a, string>> =
    async {
        let! cancel = Async.CancellationToken
        let! tracked = Git.listFiles repo None
        let! untracked = Git.untrackedFiles repo

        match tracked, untracked with
        | Error e, _
        | _, Error e -> return Error(Git.describe e)
        | Ok tracked, Ok untracked ->
            // The one of the tool can be a link that the user made; the other is only made here.
            let top = Paths.canonicalRoot parent
            let copies = Path.Combine(top, "mutants")

            match UserDirectory.create [ top; copies ] with
            | Error reason -> return Error reason
            | Ok() ->
                removeLeftovers copies

                let name =
                    (if keep then "kept-" else copyPrefix)
                    + Guid.NewGuid().ToString("N").Substring(0, 8)

                let directory = Path.Combine(copies, name)

                match tryLock directory with
                | None -> return Error $"cannot write to {copies}"
                | Some held ->
                    use _ = held

                    let atExit =
                        EventHandler(fun _ _ ->
                            if not keep then
                                remove directory |> ignore)

                    AppDomain.CurrentDomain.ProcessExit.AddHandler atExit

                    if keep then
                        warn $"the copy is {directory}"

                    try
                        match UserDirectory.create [ directory ] with
                        | Error reason -> return Error reason
                        | Ok() ->
                            copyFiles
                                (Git.repoRoot repo)
                                (tracked @ (untracked |> List.map _.Value) |> List.distinct)
                                directory
                                cancel

                            return! work directory
                    finally
                        AppDomain.CurrentDomain.ProcessExit.RemoveHandler atExit

                        if not keep && not (remove directory) then
                            warn $"the copy could not be removed: {directory}"
    }
