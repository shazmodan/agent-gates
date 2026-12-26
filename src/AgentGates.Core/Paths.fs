/// Repository-relative paths and containment checks.
module AgentGates.Core.Paths

open System
open System.Collections.Generic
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
    || (OperatingSystem.IsWindows()
        && (p.StartsWith "\\" || (p.Length >= 2 && p[1] = ':')))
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

/// Parses a path as git reports it (with `-z`): '/' is the only separator and every other
/// character, including '\\', ':' and control characters, is part of a name. Rejects only what
/// cannot be a repository path: empty, absolute, NUL, '.' or '..' segments.
let ofGitPath (path: string) : Result<RepoPath, PathError> =
    if String.IsNullOrEmpty path then
        Error EmptyPath
    elif path.Contains '\000' then
        Error(InvalidCharacters path)
    elif path.StartsWith "/" then
        Error(AbsolutePath path)
    else
        let segments = path.Split '/'

        if segments |> Array.exists (fun s -> s = ".." || s = "." || s = "") then
            Error(Traversal path)
        else
            Ok(RepoPath path)

/// Whether a full path is `root` or below it. Links are not resolved.
let isWithin (root: string) (full: string) =
    let root = Path.TrimEndingDirectorySeparator root

    String.Equals(full, root, pathComparison)
    || full.StartsWith(root + string Path.DirectorySeparatorChar, pathComparison)

/// Maximum number of links followed while resolving one path (like the OS limit for symlinks).
let private maxLinkHops = 40

let private linkTarget (path: string) : string option =
    let info: FileSystemInfo =
        if Directory.Exists path then
            DirectoryInfo path
        else
            FileInfo path

    match info.LinkTarget with
    | null -> None
    | target -> Some target

/// The characters this platform's file system treats as separators: '/' everywhere, and '\\' only
/// on Windows (on Linux and macOS '\\' is an ordinary file-name character).
let private separators =
    if OperatingSystem.IsWindows() then
        [| '/'; '\\' |]
    else
        [| '/' |]

let private splitSegments (path: string) =
    path.Split(separators, StringSplitOptions.RemoveEmptyEntries) |> List.ofArray

/// Resolves every link along an absolute path, like realpath(3), one segment at a time: '.' is
/// skipped, '..' removes the last *resolved* component (so it applies to the real directory, never
/// lexically), and a component that is a link is replaced by its target's segments (absolute
/// targets restart from their own root; relative ones continue from the link's directory), so links
/// inside link targets are followed too. Link targets are never normalized with GetFullPath.
/// Components that do not exist are appended as they are. None after too many hops (a loop) or for
/// a link target that cannot be resolved (a Windows target relative to a drive's current directory).
let private realPath (path: string) : string option =
    // GetFullPath collapses '..' in the caller's own input lexically. Inputs are trusted: a root from
    // `git rev-parse --show-toplevel`, or root + a RepoPath (which has no '..' segments).
    let full = Path.GetFullPath path
    let fsRoot = Path.GetPathRoot full

    let build (root: string) (resolved: string list) =
        List.rev resolved |> List.fold (fun acc seg -> Path.Combine(acc, seg)) root

    let rec resolve (root: string) (resolved: string list) (remaining: string list) (hops: int) =
        match remaining with
        | [] -> Some(build root resolved)
        | "." :: rest -> resolve root resolved rest hops
        | ".." :: rest ->
            let parent =
                match resolved with
                | [] -> []
                | _ :: up -> up

            resolve root parent rest hops
        | segment :: rest ->
            let next = build root (segment :: resolved)

            match linkTarget next with
            | None -> resolve root (segment :: resolved) rest hops
            | Some _ when hops >= maxLinkHops -> None
            | Some target when Path.IsPathFullyQualified target ->
                let targetRoot = Path.GetPathRoot target
                resolve targetRoot [] (splitSegments (target.Substring targetRoot.Length) @ rest) (hops + 1)
            // Rooted but not fully qualified (Windows only). "\x" starts at the root of the current
            // drive; "C:x" depends on a per-drive current directory, which cannot be known: reject it.
            | Some target when Path.IsPathRooted target ->
                if separators |> Array.contains target[0] then
                    resolve root [] (splitSegments target @ rest) (hops + 1)
                else
                    None
            | Some target -> resolve root resolved (splitSegments target @ rest) (hops + 1)

    resolve fsRoot [] (splitSegments (full.Substring fsRoot.Length)) 0
    |> Option.map Path.TrimEndingDirectorySeparator

/// Canonicalizes a directory path: absolute, no trailing separator, every link resolved.
/// The input must be trusted (e.g. from `git rev-parse --show-toplevel`): '..' in it is collapsed lexically.
let canonicalRoot (root: string) : string =
    match realPath root with
    | Some real -> real
    | None -> Path.TrimEndingDirectorySeparator(Path.GetFullPath root)

/// A set of full paths, which are compared as the file system does.
let pathSet (paths: string seq) : HashSet<string> =
    let comparer =
        if OperatingSystem.IsWindows() || OperatingSystem.IsMacOS() then
            StringComparer.OrdinalIgnoreCase
        else
            StringComparer.Ordinal

    HashSet<string>(paths, comparer)

/// Resolves a repository-relative path to an absolute path inside `root` (a canonical root from
/// `canonicalRoot`). Every link along the path, including links inside link targets, is resolved
/// and the real path must stay inside the root; otherwise the result is `SymlinkEscape`.
let resolveWithin (root: string) (path: RepoPath) : Result<string, PathError> =
    let full =
        Path.GetFullPath(Path.Combine(root, path.Value.Replace('/', Path.DirectorySeparatorChar)))

    if not (isWithin root full) then
        Error(OutsideRoot path.Value)
    else
        match realPath full with
        | None -> Error(SymlinkEscape(path.Value, "(too many links, or an unresolvable link target)"))
        | Some real when not (isWithin root real) -> Error(SymlinkEscape(path.Value, real))
        | Some _ -> Ok full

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

/// The repository-relative path for a path that a person gave, as written below the root: links inside of
/// the repository are kept, so that the caller can refuse them, and links on the way to it do not matter.
/// None when the path is not in the repository.
let findInRepository (root: string) (path: string) : RepoPath option =
    let full = Path.GetFullPath path

    let rec look (directory: string) =
        if String.IsNullOrEmpty directory then
            None
        elif String.Equals(canonicalRoot directory, root, pathComparison) then
            repoPath (Path.GetRelativePath(directory, full)) |> Result.toOption
        else
            look (Path.GetDirectoryName directory)

    look (Path.GetDirectoryName full)

/// Longest path that a `Finder` looks at. Git and Linux have no longer ones.
let maxFindLength = 4096

/// `findInRepository` for many paths that a program gave. It remembers directories, and does not look at more
/// parts of paths on the disk than `maxWork`. `root` comes from `canonicalRoot`.
type Finder(root: string, maxWork: int) =
    /// The directories that were looked at. None of them is in the repository.
    let outside = HashSet<string>(StringComparer.Ordinal)
    /// The name of the top directory that was last used: a program can have another one than git.
    let mutable top = root
    let mutable work = 0
    let mutable exceeded = false

    let below (directory: string) (full: string) =
        repoPath (Path.GetRelativePath(directory, full)) |> Result.toOption

    /// `passed` has the directories on the way up. They are outside only when nothing above them is the top.
    let rec look (full: string) (passed: string list) (directory: string) =
        if String.IsNullOrEmpty directory || outside.Contains directory then
            outside.UnionWith passed
            None
        else
            // Counted before it is done: one path can be all of the work.
            work <- work + (splitSegments directory).Length + 1

            if work > maxWork then
                exceeded <- true
                None
            elif String.Equals(canonicalRoot directory, root, pathComparison) then
                top <- directory
                below directory full
            else
                look full (directory :: passed) (Path.GetDirectoryName directory)

    /// Whether there was more to look at than allowed. What was found is not complete then.
    member _.Exceeded = exceeded

    /// None when the path is not in the repository, or longer than a path can be.
    member _.Find(path: string) : RepoPath option =
        if exceeded || path.Length > maxFindLength then
            None
        else
            let full = Path.GetFullPath(path, root)

            if isWithin root full then below root full
            elif isWithin top full then below top full
            else look full [] (Path.GetDirectoryName full)
