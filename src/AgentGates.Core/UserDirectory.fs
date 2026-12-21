/// The directory of these tools for the user. Not the one for temporary files: on many systems every user can write
/// there, and programs such as MSBuild read files from the directories above the one that they work in.
module AgentGates.Core.UserDirectory

open System
open System.IO

/// Where it is. An error when the user has none.
let find () : Result<string, string> =
    let parent =
        if OperatingSystem.IsWindows() then
            Environment.GetFolderPath Environment.SpecialFolder.LocalApplicationData
        else
            let chosen = Environment.GetEnvironmentVariable "XDG_CACHE_HOME"

            if not (String.IsNullOrEmpty chosen) && Path.IsPathFullyQualified chosen then
                chosen
            else
                match Environment.GetEnvironmentVariable "HOME" with
                | null
                | "" -> ""
                | home -> Path.Combine(home, ".cache")

    if Path.IsPathFullyQualified parent then
        Ok(Path.Combine(parent, "agent-gates"))
    else
        Error "the user has no directory for caches"

let private onlyUser =
    UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute

let private createPrivate (directory: string) =
    if OperatingSystem.IsWindows() then
        Directory.CreateDirectory directory |> ignore
    else
        Directory.CreateDirectory(directory, onlyUser) |> ignore

/// Why a directory must not be used, if so. Another user could have put files or links there.
let private refusal (directory: string) : string option =
    let info = DirectoryInfo directory

    if not (isNull info.LinkTarget) then
        Some $"{directory} is a link"
    elif
        not (OperatingSystem.IsWindows())
        && info.UnixFileMode &&& (UnixFileMode.GroupWrite ||| UnixFileMode.OtherWrite)
           <> UnixFileMode.None
    then
        Some $"other users can write to {directory}"
    else
        None

/// Makes directories that only the user can write to, and refuses those that somebody else could have made.
let create (directories: string list) : Result<unit, string> =
    directories |> List.iter createPrivate

    match directories |> List.tryPick refusal with
    | Some reason -> Error reason
    | None ->
        // Only the owner can do this, so it fails for a directory of another user. (Not for root, who can do it all.)
        if not (OperatingSystem.IsWindows()) then
            for directory in directories do
                File.SetUnixFileMode(directory, onlyUser)

        Ok()
