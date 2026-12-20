/// Matches repository-relative paths against glob patterns, without touching the file system.
module AgentGates.Core.Globs

open System
open Microsoft.Extensions.FileSystemGlobbing
open Microsoft.Extensions.FileSystemGlobbing.Abstractions

/// A set of glob patterns. A path matches when one of them does.
type Globs = private { Matcher: Matcher }

/// The directory tree that holds only one path. The library's own in-memory tree sends paths through
/// `Path.GetFullPath`, which changes names on Windows (a trailing dot or space).
type private PathDirectory(name: string, parent: DirectoryInfoBase, below: string list) =
    inherit DirectoryInfoBase()
    override _.Name = name
    override _.FullName = name
    override _.ParentDirectory = parent

    override this.EnumerateFileSystemInfos() =
        match below with
        | [] -> Seq.empty
        | [ file ] -> Seq.singleton (PathFile(file, this) :> FileSystemInfoBase)
        | directory :: rest -> Seq.singleton (PathDirectory(directory, this, rest) :> FileSystemInfoBase)

    // Only for patterns with "..", which lead out of the repository: nothing is there.
    override this.GetDirectory path =
        PathDirectory(path, this, []) :> DirectoryInfoBase

    override this.GetFile path = PathFile(path, this) :> FileInfoBase

and private PathFile(name: string, parent: DirectoryInfoBase) =
    inherit FileInfoBase()
    override _.Name = name
    override _.FullName = name
    override _.ParentDirectory = parent

/// Longest pattern, in characters.
let private maxPatternLength = 1_000

/// Whether a person can have meant a pattern: one that matches nothing in a repository, whatever is in it,
/// is an error. The reason continues a sentence that starts with the pattern.
let validate (pattern: string) : Result<unit, string> =
    if String.IsNullOrWhiteSpace pattern then
        Error "is empty"
    elif pattern.Length > maxPatternLength then
        Error $"is longer than {maxPatternLength} characters"
    elif pattern |> Seq.exists Char.IsControl then
        Error "has control characters"
    elif pattern.Contains '\\' then
        Error "has a '\\'; use '/' between directories"
    elif pattern.StartsWith '/' || (pattern.Length > 1 && pattern[1] = ':') then
        Error "must be relative to the top of the repository"
    elif pattern.Split '/' |> Array.exists (fun part -> part = ".." || part = ".") then
        Error "must not have '.' or '..' as a directory"
    else
        Ok()

/// Prepares patterns such as `tests/**` or `**/*.Tests/**`. Case is ignored on every platform, so that
/// a check gives the same result everywhere.
let create (patterns: string seq) : Globs =
    let matcher = Matcher StringComparison.OrdinalIgnoreCase
    patterns |> Seq.iter (fun p -> matcher.AddInclude p |> ignore)
    { Matcher = matcher }

/// Most directories in a path. The library recurses for each one, and about 2 500 overflow a stack of
/// 1 MB, which ends the process.
let maxDepth = 500

/// Longest path, in characters.
let maxLength = 4_096

/// Whether a path is short enough to be matched. Check this for every path from a repository: a path
/// that cannot be matched must be an error, not a path without a match.
let isWithinLimits (path: string) : bool =
    path.Length <= maxLength && path.AsSpan().Count '/' <= maxDepth

/// Whether a repository-relative path with '/' separators matches one of the patterns. Throws when the
/// path is not within the limits.
let isMatch (globs: Globs) (path: string) : bool =
    if not (isWithinLimits path) then
        invalidArg (nameof path) "the path is too long or too deep to be matched"

    let root = PathDirectory("", null, List.ofArray (path.Split '/'))
    globs.Matcher.Execute(root).HasMatches
