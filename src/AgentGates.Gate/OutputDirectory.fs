/// The directory `.gate` of a repository, where steps and the tool itself write.
module AgentGates.Gate.OutputDirectory

open System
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
                if not ignore.Exists then
                    File.WriteAllText(ignore.FullName, "*\n")

                Ok directory))

/// Makes an empty directory for a step, so that a result of an earlier run is never taken for one of this.
let forStep (root: string) (id: string) : Result<string, string> =
    create root
    |> Result.bind (fun _ ->
        guard (fun () ->
            enter root [ name; "run"; id ]
            |> Result.map (fun directory ->
                // Links in it are removed, not followed.
                Directory.Delete(directory, true)
                Directory.CreateDirectory(directory).FullName)))
