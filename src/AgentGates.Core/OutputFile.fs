/// Writes the report to a file.
module AgentGates.Core.OutputFile

open System
open System.IO
open System.Text

/// Where `--output` may write. The path comes from the person who runs the tool, but what is there in the
/// repository comes from the change: a link would lead the report to another place.
let resolve (repoRoot: string) (output: string) : Result<string, string> =
    try
        let full = Path.GetFullPath output

        let target =
            match Paths.findInRepository repoRoot full with
            | None -> Ok full
            | Some path when (path.Value + "/").StartsWith(".git/", StringComparison.OrdinalIgnoreCase) ->
                Error "is in the directory of git"
            | Some path ->
                let isLink =
                    path.Value.Split '/'
                    |> Seq.scan (fun directory name -> Path.Combine(directory, name)) repoRoot
                    |> Seq.skip 1
                    |> Seq.exists (fun part -> not (isNull (FileInfo part).LinkTarget))

                if isLink then
                    Error "goes through a symbolic link in the repository"
                else
                    Ok full

        match target with
        | Ok full when Directory.Exists full -> Error "is a directory"
        | other -> other
    with
    | :? IOException
    | :? UnauthorizedAccessException
    | :? ArgumentException
    | :? NotSupportedException as ex -> Error ex.Message

/// Writes a report, and makes the directories for it.
let write (path: string) (report: string) : Result<unit, string> =
    try
        match Path.GetDirectoryName path with
        | null
        | "" -> ()
        | directory -> Directory.CreateDirectory directory |> ignore

        File.WriteAllText(path, report, UTF8Encoding false)
        Ok()
    with
    | :? IOException
    | :? UnauthorizedAccessException as ex -> Error ex.Message

/// Standard output and standard error. For another program always UTF-8, as the reports in files: Windows would use
/// the code page of the console, which does not have every letter.
let standardStreams () : TextWriter * TextWriter =
    let forProgram (stream: Stream) =
        new StreamWriter(stream, UTF8Encoding false, AutoFlush = true) :> TextWriter

    (if Console.IsOutputRedirected then
         forProgram (Console.OpenStandardOutput())
     else
         Console.Out),
    (if Console.IsErrorRedirected then
         forProgram (Console.OpenStandardError())
     else
         Console.Error)
