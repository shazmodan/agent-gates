/// Which files fsharp-analyzers looked at. It only says so in its output, one on each line, so a line counts when
/// exactly one file on the disk can be the reason for it (ADR-044).
module AgentGates.Gate.SeenFiles

open System
open System.Collections.Generic
open System.IO
open System.Runtime.InteropServices
open System.Text.RegularExpressions
open AgentGates.Core

let private seenFile =
    Regex(
        @"^\[[0-9:.]+\] \[FSharp\.Analyzers\.Cli\] info: Running analyzers for (.+)$",
        RegexOptions.CultureInvariant ||| RegexOptions.NonBacktracking
    )

/// The files that the tool names with `--verbosity d`. Only full paths, exactly as they are written: anything else
/// could stand for another file.
let parse (output: string) : string list =
    output.Split '\n'
    |> List.ofArray
    |> List.map (fun line ->
        // Elsewhere it is a part of the name.
        if OperatingSystem.IsWindows() && line.EndsWith '\r' then
            line.Substring(0, line.Length - 1)
        else
            line)
    |> List.map seenFile.Match
    |> List.filter _.Success
    |> List.map _.Groups[1].Value
    |> List.filter (fun path -> path.Length <= Paths.maxFindLength && Path.IsPathFullyQualified path)
    |> List.distinct

/// The names in a directory, or none when it cannot be read. Each directory is read once.
let private entriesOnDisk () : string -> string list =
    let known = Dictionary<string, string list>(StringComparer.Ordinal)

    fun directory ->
        match known.TryGetValue directory with
        | true, names -> names
        | false, _ ->
            let names =
                try
                    Directory.EnumerateFileSystemEntries directory
                    |> Seq.map Path.GetFileName
                    |> List.ofSeq
                with
                | :? IOException
                | :? UnauthorizedAccessException -> []

            known[directory] <- names
            names

[<DllImport("kernel32.dll", ExactSpelling = true)>]
extern uint32 private GetOEMCP()

[<DllImport("kernel32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)>]
extern int private WideCharToMultiByte(
    uint32 codePage,
    uint32 flags,
    string text,
    int length,
    byte[] bytes,
    int size,
    nativeint defaultChar,
    nativeint usedDefaultChar
)

/// How a name looks in the output of a program of .NET on Windows, which is read as UTF-8. Without a console of its
/// own it writes in the OEM code page: a character that this does not have is a similar one or a question mark. .NET
/// calls the same function for it.
let asWrittenOnWindows (name: string) : string =
    if name = "" || name |> Seq.forall Char.IsAscii then
        name
    else
        // No code page has longer characters.
        let bytes = Array.zeroCreate<byte>(name.Length * 4)

        let length =
            WideCharToMultiByte(GetOEMCP(), 0u, name, name.Length, bytes, bytes.Length, 0n, 0n)

        Text.Encoding.UTF8.GetString(bytes, 0, length)

let private segmentsOf (path: string) =
    path.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries)
    |> List.ofArray

/// The files below `root` that look like a path in the output. `entries` has the names in a directory, and how each
/// one is written.
let private filesFor
    (root: string)
    (asWritten: string -> string)
    (entries: string -> (string * string) list)
    (written: string)
    : string list =
    let isSame (a: string) (b: string) =
        a.Equals(b, StringComparison.OrdinalIgnoreCase)

    let rec skipRoot (names: string list) (written: string list) =
        match names, written with
        | [], rest -> Some rest
        | name :: names, first :: rest when isSame (asWritten name) first -> skipRoot names rest
        | _ -> None

    let below (directories: string list) (segment: string) =
        [
            for directory in directories do
                for name, look in entries directory do
                    if isSame look segment then
                        Path.Combine(directory, name)
        ]

    match skipRoot (segmentsOf root) (segmentsOf (Path.GetFullPath written)) with
    | None -> []
    | Some segments -> segments |> List.fold below [ root ]

/// Whether the tool looked at a file, by its full path; an error when a name on the disk goes on after a line break,
/// because its end could be a line that names another file. `asWritten` is for Windows, where names can look different
/// in the output, see `asWrittenOnWindows`.
let read (asWritten: (string -> string) option) (root: string) (output: string) : Result<string -> bool, string> =
    let written = parse output
    let entries = entriesOnDisk ()

    let goesOn (path: string) =
        let start = Path.GetFileName path + "\n"

        entries (Path.GetDirectoryName path)
        |> List.exists _.StartsWith(start, StringComparison.Ordinal)

    if written.IsEmpty then
        // Every project has files, such as those that the build makes.
        Error "it does not say which files it looked at"
    else
        match written |> List.tryFind goesOn with
        | Some path ->
            Error
                $"a file name has a line break, so it is not clear which files the tool looked at: {Text.sanitizeForTerminal path}"
        | None ->
            let files =
                match asWritten with
                | None -> written
                | Some asWritten ->
                    let known = Dictionary<string, (string * string) list>(StringComparer.Ordinal)

                    let withLooks directory =
                        match known.TryGetValue directory with
                        | true, found -> found
                        | false, _ ->
                            let found = entries directory |> List.map (fun name -> name, asWritten name)
                            known[directory] <- found
                            found

                    written
                    |> List.collect (fun path ->
                        match filesFor root asWritten withLooks path with
                        | [ file ] -> [ file ]
                        | _ -> [])

            // A project can have its files through a link: git has other names then.
            let seen =
                Paths.pathSet (files |> List.collect (fun path -> [ path; Paths.canonicalRoot path ]))

            Ok(fun path -> seen.Contains path || seen.Contains(Paths.canonicalRoot path))
