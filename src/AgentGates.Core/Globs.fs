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

/// Prepares patterns such as `tests/**` or `**/*.Tests/**`. Case is ignored on every platform, so that
/// a check gives the same result everywhere.
let create (patterns: string seq) : Globs =
    let matcher = Matcher StringComparison.OrdinalIgnoreCase
    patterns |> Seq.iter (fun p -> matcher.AddInclude p |> ignore)
    { Matcher = matcher }

/// Whether a repository-relative path with '/' separators matches one of the patterns.
let isMatch (globs: Globs) (path: string) : bool =
    let root = PathDirectory("", null, List.ofArray (path.Split '/'))
    globs.Matcher.Execute(root).HasMatches
