/// What the language scanners share: bounded text for output, git's line numbering, and a thread
/// for parsing hostile input.
module AgentGates.ChangeGuard.Scanning

open System
open System.Collections.Generic
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.ChangeGuard.Model

/// Longest snippet kept, in characters; bounds memory for hostile input.
let maxSnippet = 1000

/// Longest source excerpt in a message.
let maxExcerpt = 80

/// Longest enclosing symbol kept as it is. Without a bound, nested types with long names would
/// take memory proportional to the depth times the file size.
let private maxSymbol = 1000

/// Longest time for scanning a file, for all its parses together. Both parsers have inputs that take (nearly) forever, and
/// they do not react to cancellation.
let parseTimeout = TimeSpan.FromSeconds 20.0

/// Stack for parsing: enough for everything the scanners let through.
let private parserStackSize = 256 * 1024 * 1024

/// The start of a text, at most `limit` characters, without splitting a surrogate pair.
let prefix (limit: int) (text: string) : string =
    if text.Length <= limit then
        text
    elif Char.IsHighSurrogate text[limit - 1] then
        text.Substring(0, limit - 1)
    else
        text.Substring(0, limit)

/// Like `prefix`, with "…" where text was cut off.
let truncate (limit: int) (text: string) : string =
    if text.Length <= limit then
        text
    else
        prefix limit text + "…"

/// Replaces the end of an overlong symbol with a hash of the whole, so symbols stay distinct.
let private boundSymbol (symbol: string) =
    if symbol.Length <= maxSymbol then
        symbol
    else
        let hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes symbol))
        prefix (maxSymbol / 2) symbol + "…" + hash.Substring(0, 16)

/// The symbol of a declaration `name` inside the symbol `scope`.
let nestedSymbol (scope: string) (name: string) : string =
    let name = Text.normalizeWhitespace name
    boundSymbol (if scope = "" then name else scope + "." + name)

/// The first index in a sorted sequence for which `isBefore` is false.
let firstIndex (count: int) (isBefore: int -> bool) : int =
    let mutable low = 0
    let mutable high = count

    while low < high do
        let mid = low + (high - low) / 2

        if isBefore mid then low <- mid + 1 else high <- mid

    low

/// The offset at which each line starts. Lines are counted like git does: only '\n' ends one.
let lineStarts (text: string) : List<int> =
    let starts = List<int>([ 0 ])

    for i in 0 .. text.Length - 1 do
        if text[i] = '\n' then
            starts.Add(i + 1)

    starts

/// Converts offsets (the end is exclusive) to 1-based lines and columns.
let locate (path: string) (starts: List<int>) (startOffset: int) (endOffset: int) : Location =
    let position offset =
        let line = firstIndex starts.Count (fun i -> starts[i] <= offset)
        line, offset - starts[line - 1] + 1

    let startLine, startColumn = position startOffset
    let endLine, endColumn = position endOffset

    {
        Path = path
        StartLine = startLine
        StartColumn = startColumn
        EndLine = endLine
        EndColumn = endColumn
    }

/// Returns one shared copy of equal strings: hostile input can repeat a long snippet per occurrence.
let interner () : string -> string =
    let interned = Dictionary<string, string>()

    fun s ->
        match interned.TryGetValue s with
        | true, existing -> existing
        | _ ->
            interned[s] <- s
            s

/// The occurrences of two parses of the same text, in source order and without duplicates. A
/// construct that one parse reports and the other only counts is reported.
let merge (first: Occurrence list) (second: Occurrence list) : Occurrence list =
    let counted, reported = List.partition (fun o -> o.CountOnly) (first @ second)

    reported @ counted
    |> List.distinctBy (fun o -> struct (o.RuleId, o.Location.StartLine, o.Location.StartColumn, o.Snippet))
    |> List.sortBy (fun o -> o.Location.StartLine, o.Location.StartColumn)

/// A scanner together with the time limit that it uses, so that a test can see the limit.
type internal LimitedScanner = { Limit: TimeSpan; Scan: Scanner }

/// Runs a function on a thread with a large stack. None when it takes longer than `limit`. .NET cannot
/// stop a thread, so it is left behind as a background thread; the token asks it to stop, which it
/// does as soon as it is not inside a parser.
let private onParserThread (limit: TimeSpan) (work: CancellationToken -> 'T) : 'T option =
    let completion = TaskCompletionSource<'T>()
    // Not disposed, because the thread may still use it.
    let cancellation = new CancellationTokenSource()

    let body () =
        try
            completion.SetResult(work cancellation.Token)
        with ex ->
            completion.SetException ex

    let thread = Thread(body, parserStackSize)
    thread.IsBackground <- true
    thread.Start()

    if thread.Join limit then
        Some(completion.Task.GetAwaiter().GetResult())
    else
        cancellation.Cancel()
        None

/// Scans a file on a thread with a large stack, and gives up after `limit`. `work` reports the
/// occurrences of each parse, so that those found before giving up are kept; the ones in its result
/// are ignored.
let scanWithin (limit: TimeSpan) (work: CancellationToken -> (Occurrence list -> unit) -> FileScan) : FileScan =
    let found = ref []

    let report occurrences =
        found.Value <- merge found.Value occurrences

    let result =
        onParserThread limit (fun cancellation -> work cancellation report)
        |> Option.defaultValue
            { skipped "code takes too long to parse; not scanned completely" with
                TimedOut = true
            }

    { result with
        Occurrences = found.Value
    }

/// A scanner that runs `scanText`, the part of a scanner for one language, within a time limit.
let internal limitedTo
    (limit: TimeSpan)
    (scanText: string -> string -> CancellationToken -> (Occurrence list -> unit) -> FileScan)
    : LimitedScanner =
    {
        Limit = limit
        Scan = fun path text -> scanWithin limit (scanText path text)
    }
