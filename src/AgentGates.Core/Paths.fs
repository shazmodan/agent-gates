/// Repository-relative paths and containment checks.
module AgentGates.Core.Paths

open System
open System.IO

/// Why a path was rejected.
type PathError =
    | EmptyPath
    | InvalidCharacters of path: string
    | AbsolutePath of path: string
    | Traversal of path: string
    | OutsideRoot of path: string
    | SymlinkEscape of path: string * target: string

/// A human-readable description of a path error.
let describe (error: PathError) : string =
    match error with
    | EmptyPath -> "empty path"
    | InvalidCharacters p -> $"path contains invalid characters: {Text.sanitizeForTerminal p}"
    | AbsolutePath p -> $"path must be relative to the repository: {Text.sanitizeForTerminal p}"
    | Traversal p -> $"path must not contain '..' segments: {Text.sanitizeForTerminal p}"
    | OutsideRoot p -> $"path is outside the repository: {Text.sanitizeForTerminal p}"
    | SymlinkEscape(p, t) ->
        $"path {Text.sanitizeForTerminal p} is a link to {Text.sanitizeForTerminal t}, outside the repository"

/// A path relative to the repository root, using '/' separators, without '.' or '..' segments.
[<Struct; CustomEquality; CustomComparison>]
type RepoPath =
    private
    | RepoPath of string

    /// The path text, with '/' separators.
    member this.Value =
        let (RepoPath v) = this
        v

    override this.ToString() = this.Value

    override this.Equals(other) =
        match other with
        | :? RepoPath as o -> String.Equals(this.Value, o.Value, StringComparison.Ordinal)
        | _ -> false

    override this.GetHashCode() =
        StringComparer.Ordinal.GetHashCode this.Value

    interface IComparable with
        member this.CompareTo(other) =
            match other with
            | :? RepoPath as o -> String.CompareOrdinal(this.Value, o.Value)
            | _ -> invalidArg "other" "not a RepoPath"

let private pathComparison =
    if OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() then
        StringComparison.OrdinalIgnoreCase
    else
        StringComparison.Ordinal

let private looksAbsolute (p: string) =
    p.StartsWith "/"
    || p.StartsWith "\\"
    || (p.Length >= 2 && p[1] = ':')
    || Path.IsPathRooted p

/// Parses a repository-relative path. Accepts '\' or '/' separators; rejects absolute paths,
/// '..' segments, empty paths and control characters.
let repoPath (path: string) : Result<RepoPath, PathError> =
    if String.IsNullOrWhiteSpace path then
        Error EmptyPath
    elif path |> Seq.exists (fun c -> c < ' ' || c = '\u007F') then
        Error(InvalidCharacters path)
    elif looksAbsolute path then
        Error(AbsolutePath path)
    else
        let segments =
            path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries)
            |> Array.filter (fun s -> s <> ".")

        if segments |> Array.contains ".." then
            Error(Traversal path)
        elif segments.Length = 0 then
            Error EmptyPath
        else
            Ok(RepoPath(String.Join("/", segments)))

let private isWithin (root: string) (full: string) =
    let root = Path.TrimEndingDirectorySeparator root

    String.Equals(full, root, pathComparison)
    || full.StartsWith(root + string Path.DirectorySeparatorChar, pathComparison)

/// Canonicalizes a directory path (absolute, no trailing separator, links in the root itself resolved).
let canonicalRoot (root: string) : string =
    let full = Path.TrimEndingDirectorySeparator(Path.GetFullPath root)
    let info = DirectoryInfo full

    match info.LinkTarget with
    | null -> full
    | _ ->
        match info.ResolveLinkTarget true with
        | null -> full
        | target -> Path.TrimEndingDirectorySeparator(Path.GetFullPath target.FullName)

let private linkTargetOf (path: string) : string option =
    let info: FileSystemInfo =
        if Directory.Exists path then
            DirectoryInfo path
        else
            FileInfo path

    if info.Exists && not (isNull info.LinkTarget) then
        match info.ResolveLinkTarget true with
        | null -> Some(Path.GetFullPath(Path.Combine(Path.GetDirectoryName path, info.LinkTarget)))
        | target -> Some(Path.GetFullPath target.FullName)
    else
        None

/// Resolves a repository-relative path to an absolute path inside `root` (a canonical root from
/// `canonicalRoot`). Fails when the path, or any existing link along it, points outside the root.
let resolveWithin (root: string) (path: RepoPath) : Result<string, PathError> =
    let full =
        Path.GetFullPath(Path.Combine(root, path.Value.Replace('/', Path.DirectorySeparatorChar)))

    if not (isWithin root full) then
        Error(OutsideRoot path.Value)
    else
        // Check every existing component from the root down for links that leave the root.
        let segments = path.Value.Split '/'

        let rec check (current: string) (remaining: string list) =
            match remaining with
            | [] -> Ok full
            | segment :: rest ->
                let next = Path.Combine(current, segment)

                match linkTargetOf next with
                | Some target when not (isWithin root target) -> Error(SymlinkEscape(path.Value, target))
                | _ -> check next rest

        check root (List.ofArray segments)

/// Converts an absolute path inside `root` into a repository-relative path.
let toRepoPath (root: string) (fullPath: string) : Result<RepoPath, PathError> =
    let full = Path.GetFullPath fullPath

    if
        not (isWithin root full)
        || String.Equals(Path.TrimEndingDirectorySeparator root, full, pathComparison)
    then
        Error(OutsideRoot fullPath)
    else
        repoPath (Path.GetRelativePath(root, full))
