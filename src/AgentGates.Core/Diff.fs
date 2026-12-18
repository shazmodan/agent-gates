/// Pure parser for `git diff --unified=0` output.
module AgentGates.Core.Diff

open System
open System.Text
open System.Text.RegularExpressions

/// How a file changed.
type FileStatus =
    | Added
    | Modified
    | Deleted
    | Renamed of oldPath: string

/// One file in a diff. Line numbers are 1-based.
type FileChange =
    {
        Path: string
        Status: FileStatus
        /// Head line numbers of added lines.
        AddedLines: Set<int>
        /// Base line numbers of removed lines.
        RemovedLines: Set<int>
        /// Binary files carry no line information.
        IsBinary: bool
    }

/// Decodes a path as git prints it: either plain, or in double quotes with C-style escapes,
/// where non-ASCII bytes appear as octal escapes of their UTF-8 encoding.
let unquotePath (raw: string) : string =
    if raw.Length >= 2 && raw.StartsWith "\"" && raw.EndsWith "\"" then
        let body = raw.Substring(1, raw.Length - 2)
        let bytes = Collections.Generic.List<byte>()
        let mutable i = 0

        while i < body.Length do
            let c = body[i]

            if c = '\\' && i + 1 < body.Length then
                let n = body[i + 1]

                let isOctal (ch: char) = ch >= '0' && ch <= '7'

                if i + 3 < body.Length && isOctal n && isOctal body[i + 2] && isOctal body[i + 3] then
                    bytes.Add(Convert.ToByte(body.Substring(i + 1, 3), 8))
                    i <- i + 4
                else
                    let decoded =
                        match n with
                        | 'a' -> 7uy
                        | 'b' -> 8uy
                        | 't' -> 9uy
                        | 'n' -> 10uy
                        | 'v' -> 11uy
                        | 'f' -> 12uy
                        | 'r' -> 13uy
                        | other -> byte other

                    bytes.Add decoded
                    i <- i + 2
            else
                bytes.AddRange(Encoding.UTF8.GetBytes(string c))
                i <- i + 1

        Encoding.UTF8.GetString(bytes.ToArray())
    else
        raw

let private stripPrefix (prefix: string) (path: string) =
    if path.StartsWith prefix then
        path.Substring prefix.Length
    else
        path

/// Reads a `--- a/x` / `+++ b/x` path; returns None for /dev/null.
let private markerPath (prefix: string) (rest: string) =
    let rest = rest.TrimEnd('\r')
    // git appends a tab when the name contains spaces in some versions; drop a trailing tab part.
    let rest =
        if not (rest.StartsWith "\"") && rest.Contains '\t' then
            rest.Substring(0, rest.IndexOf '\t')
        else
            rest

    if rest = "/dev/null" then
        None
    else
        Some(stripPrefix prefix (unquotePath rest))

/// Paths from a `diff --git a/X b/Y` header. Unquoted names with spaces are ambiguous; this
/// resolves them when both names are equal (the case without a rename, where it matters).
let private headerPaths (rest: string) : (string * string) option =
    let rest = rest.TrimEnd('\r')

    if rest.StartsWith "\"" then
        // Quoted first name: find its closing quote.
        let mutable i = 1
        let mutable closed = -1

        while closed < 0 && i < rest.Length do
            if rest[i] = '\\' then i <- i + 2
            elif rest[i] = '"' then closed <- i
            else i <- i + 1

        if closed < 0 then
            None
        else
            let a = unquotePath (rest.Substring(0, closed + 1))
            let b = unquotePath (rest.Substring(closed + 1).TrimStart())
            Some(stripPrefix "a/" a, stripPrefix "b/" b)
    elif rest.EndsWith "\"" then
        let start = rest.LastIndexOf(" \"")

        if start < 0 then
            None
        else
            Some(
                stripPrefix "a/" (rest.Substring(0, start)),
                stripPrefix "b/" (unquotePath (rest.Substring(start + 1)))
            )
    else if
        // "a/P b/P": length is 2·|P| + 5.
        (rest.Length - 5) % 2 = 0 && rest.Length >= 7
    then
        let len = (rest.Length - 5) / 2
        let a = rest.Substring(0, 2 + len)
        let b = rest.Substring(3 + len)

        if a.StartsWith "a/" && b.StartsWith "b/" && a.Substring 2 = b.Substring 2 then
            Some(a.Substring 2, b.Substring 2)
        else
            None
    else
        None

let private hunkRegex =
    Regex(
        @"^@@ -(\d+)(?:,(\d+))? \+(\d+)(?:,(\d+))? @@",
        RegexOptions.CultureInvariant ||| RegexOptions.NonBacktracking
    )

type private Builder =
    {
        OldPath: string option
        NewPath: string option
        HeaderOld: string option
        HeaderNew: string option
        IsNew: bool
        IsDeleted: bool
        RenameFrom: string option
        RenameTo: string option
        Binary: bool
        /// After the first hunk header, '--- '/'+++ ' lines are content, not file headers.
        InHunk: bool
        Added: Set<int>
        Removed: Set<int>
    }

let private emptyBuilder =
    {
        OldPath = None
        NewPath = None
        HeaderOld = None
        HeaderNew = None
        IsNew = false
        IsDeleted = false
        RenameFrom = None
        RenameTo = None
        Binary = false
        InHunk = false
        Added = Set.empty
        Removed = Set.empty
    }

let private finish (b: Builder) : FileChange option =
    let newPath = b.RenameTo |> Option.orElse b.NewPath |> Option.orElse b.HeaderNew

    let oldPath = b.RenameFrom |> Option.orElse b.OldPath |> Option.orElse b.HeaderOld

    let status, path =
        if b.IsNew then
            Some Added, newPath
        elif b.IsDeleted then
            Some Deleted, oldPath
        else
            match b.RenameFrom, b.RenameTo with
            | Some f, Some _ -> Some(Renamed f), newPath
            | _ -> Some Modified, newPath |> Option.orElse oldPath

    match status, path with
    | Some s, Some p ->
        Some
            {
                Path = p
                Status = s
                AddedLines = b.Added
                RemovedLines = b.Removed
                IsBinary = b.Binary
            }
    | _ -> None

let private range (start: int) (count: int) =
    if count <= 0 then
        Set.empty
    else
        Set.ofSeq (seq { start .. start + count - 1 })

/// Most changed lines (added + removed, all files) one diff may describe; bounds memory use.
[<Literal>]
let MaxChangedLines = 2_000_000

let private tryInt (g: Group) (fallback: int) =
    if not g.Success then
        Some fallback
    else
        match Int32.TryParse(g.Value, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with
        | true, v -> Some v
        | _ -> None

/// Parses the output of `git diff --unified=0` (any number of files). Content lines are ignored;
/// only hunk headers and file headers are read, so CRLF content and `\ No newline` markers are harmless.
/// Fails when a hunk header has numbers out of range or the diff describes more than
/// `MaxChangedLines` changed lines.
let parse (diffText: string) : Result<FileChange list, string> =
    let lines = Text.splitLines diffText
    let results = Collections.Generic.List<FileChange>()
    let mutable current: Builder option = None
    let mutable total = 0L
    let mutable failure: string option = None

    let flush () =
        match current with
        | Some b ->
            match finish b with
            | Some fc -> results.Add fc
            | None -> ()
        | None -> ()

    for line in lines do
        if failure.IsSome then
            ()
        elif line.StartsWith "diff --git " then
            flush ()

            let header = headerPaths (line.Substring "diff --git ".Length)

            current <-
                Some
                    { emptyBuilder with
                        HeaderOld = header |> Option.map fst
                        HeaderNew = header |> Option.map snd
                    }
        else
            match current with
            | None -> ()
            | Some b ->
                let updated =
                    if line.StartsWith "@@ " then
                        let m = hunkRegex.Match line

                        match
                            m.Success,
                            tryInt m.Groups[1] 0,
                            tryInt m.Groups[2] 1,
                            tryInt m.Groups[3] 0,
                            tryInt m.Groups[4] 1
                        with
                        | true, Some oldStart, Some oldCount, Some newStart, Some newCount when
                            int64 oldStart + int64 oldCount < int64 Int32.MaxValue
                            && int64 newStart + int64 newCount < int64 Int32.MaxValue
                            ->
                            total <- total + int64 oldCount + int64 newCount

                            if total > int64 MaxChangedLines then
                                failure <- Some $"diff describes more than {MaxChangedLines} changed lines"
                                b
                            else
                                { b with
                                    InHunk = true
                                    Removed = Set.union b.Removed (range oldStart oldCount)
                                    Added = Set.union b.Added (range newStart newCount)
                                }
                        | true, _, _, _, _ ->
                            failure <- Some $"invalid hunk header: {Text.sanitizeForTerminal line}"
                            b
                        | false, _, _, _, _ -> b
                    elif b.InHunk then
                        b
                    elif line.StartsWith "--- " then
                        { b with
                            OldPath = markerPath "a/" (line.Substring 4)
                        }
                    elif line.StartsWith "+++ " then
                        { b with
                            NewPath = markerPath "b/" (line.Substring 4)
                        }
                    elif line.StartsWith "new file mode" then
                        { b with IsNew = true }
                    elif line.StartsWith "deleted file mode" then
                        { b with IsDeleted = true }
                    elif line.StartsWith "rename from " then
                        { b with
                            RenameFrom = Some(unquotePath (line.Substring("rename from ".Length).TrimEnd('\r')))
                        }
                    elif line.StartsWith "rename to " then
                        { b with
                            RenameTo = Some(unquotePath (line.Substring("rename to ".Length).TrimEnd('\r')))
                        }
                    elif line.StartsWith "Binary files " || line = "GIT binary patch" then
                        { b with Binary = true }
                    else
                        b

                current <- Some updated

    match failure with
    | Some f -> Error f
    | None ->
        flush ()
        Ok(List.ofSeq results)
