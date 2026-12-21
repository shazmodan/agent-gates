/// The directory `.gate` of a repository, where steps and the tool itself write.
module AgentGates.Gate.OutputDirectory

open System
open System.Collections.Generic
open System.IO

/// The name of the directory at the top of the repository.
let name = ".gate"

/// Goes down from the root and makes the directories that are not there. The repository decides what is there
/// now, so a link is refused: it would lead to another place.
let private enter (root: string) (parts: string list) : Result<string, string> =
    (Ok root, parts)
    ||> List.fold (fun state part ->
        state
        |> Result.bind (fun parent ->
            let info = DirectoryInfo(Path.Combine(parent, part))

            if not (isNull info.LinkTarget) then
                Error $"{info.FullName} is a symbolic link"
            elif File.Exists info.FullName then
                Error $"{info.FullName} is a file"
            else
                info.Create()
                Ok info.FullName))

let private guard (work: unit -> Result<'a, string>) : Result<'a, string> =
    try
        work ()
    with
    | :? IOException
    | :? UnauthorizedAccessException as ex -> Error ex.Message

/// Makes `.gate`, which git ignores from then on.
let create (root: string) : Result<string, string> =
    guard (fun () ->
        enter root [ name ]
        |> Result.bind (fun directory ->
            let ignore = FileInfo(Path.Combine(directory, ".gitignore"))

            if not (isNull ignore.LinkTarget) then
                Error $"{ignore.FullName} is a symbolic link"
            else
                // The repository may have brought one that ignores nothing.
                if
                    not ignore.Exists
                    || ignore.Length <> 2L
                    || File.ReadAllText ignore.FullName <> "*\n"
                then
                    File.WriteAllText(ignore.FullName, "*\n")

                Ok directory))

/// Makes sure that no other run uses the directory until the result is disposed.
let lockFor (root: string) : Result<IDisposable, string> =
    create root
    |> Result.bind (fun directory ->
        let file = FileInfo(Path.Combine(directory, "lock"))

        if not (isNull file.LinkTarget) then
            Error $"{file.FullName} is a symbolic link"
        else
            try
                Ok(new FileStream(file.FullName, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            with
            | :? IOException
            | :? UnauthorizedAccessException as ex ->
                Error $"cannot lock {file.FullName}; is another gate running in this repository? ({ex.Message})")

let private stepParts id = [ name; "run"; id ]

/// The path of a file in the directory of a step, when no part of it is a link now. The step ran code of the
/// repository, which could have replaced any of them.
let findResult (root: string) (id: string) (relativePath: string) : Result<string, string> =
    let parts = stepParts id @ List.ofArray (relativePath.Split '/')

    (Ok root, parts)
    ||> List.fold (fun state part ->
        state
        |> Result.bind (fun parent ->
            let info = FileInfo(Path.Combine(parent, part))

            if isNull info.LinkTarget then
                Ok info.FullName
            else
                Error $"{info.FullName} is a symbolic link"))

/// Most files and directories that a step may leave.
let private maxEntries = 20_000

/// The files in the directory of a step and below it, with paths that start there. Links are left out.
let listResults (root: string) (id: string) : Result<string list, string> =
    findResult root id "."
    |> Result.bind (fun top ->
        guard (fun () ->
            let files = List<string>()
            let waiting = Stack [ top ]
            let mutable count = 0

            while waiting.Count > 0 && count <= maxEntries do
                for entry in DirectoryInfo(waiting.Pop()).EnumerateFileSystemInfos() do
                    count <- count + 1

                    if count <= maxEntries && isNull entry.LinkTarget then
                        match entry with
                        | :? DirectoryInfo -> waiting.Push entry.FullName
                        | _ -> files.Add(Path.GetRelativePath(top, entry.FullName).Replace('\\', '/'))

            if count > maxEntries then
                Error $"the step left more than {maxEntries} files"
            else
                Ok(files |> Seq.sort |> List.ofSeq)))

/// Removes what is in a directory. Links are removed, not followed: `Directory.Delete` cannot remove a
/// directory with a junction in it.
let private clear (directory: string) =
    let directories = List<string>()
    let waiting = Stack [ directory ]

    while waiting.Count > 0 do
        let current = waiting.Pop()
        directories.Add current

        for entry in DirectoryInfo(current).GetFileSystemInfos() do
            match entry with
            | :? DirectoryInfo when isNull entry.LinkTarget -> waiting.Push entry.FullName
            | :? DirectoryInfo when OperatingSystem.IsWindows() -> Directory.Delete entry.FullName
            | _ ->
                // Windows does not delete a read-only file.
                if OperatingSystem.IsWindows() && isNull entry.LinkTarget then
                    entry.Attributes <- FileAttributes.Normal

                File.Delete entry.FullName

    // A directory was found before those in it. The first one stays.
    for found in directories |> Seq.skip 1 |> Seq.rev do
        Directory.Delete found

/// Makes an empty directory for a step, so that a result of an earlier run is never taken for one of this.
let forStep (root: string) (id: string) : Result<string, string> =
    create root
    |> Result.bind (fun _ ->
        guard (fun () ->
            enter root (stepParts id)
            |> Result.map (fun directory ->
                clear directory
                directory)))
