/// Writes all mutants into the code at once, each behind a switch, so that one build is enough. Pure.
module AgentGates.FsMutate.Schemata

open System.Text
open AgentGates.FsMutate.Model

/// The place of a mutant in the code that was written, all on one line.
type Placed =
    {
        Id: int
        Line: int
        /// The whole expression with its switch, in columns from 0. The end is not a part of it.
        Whole: int * int
        /// The new text in it.
        Changed: int * int
    }

/// The module with the switches. Test programs load it with the code.
let controlFile = "FsMutateRuntime.Control.fs"

let private switch (id: int) =
    $"(if global.FsMutateRuntime.Control.active {id} then ("

/// The text of a file with its mutants, and where they are. Those that are not `Pending` are left out. Mutants are
/// next to or inside of each other, as expressions are; those inside are kept in the original of the outer one.
let rewrite (text: string) (mutants: Mutant list) : string * Placed list =
    let starts = lineStarts text
    let result = StringBuilder(text.Length * 2)
    let placed = ResizeArray<Placed>()

    let copy first last =
        result.Append(text, first, last - first) |> ignore

    /// Writes a part of a line, given where the line starts in the text and in the result.
    let rec render lineStart lineResult first last (mutants: Mutant list) =
        match mutants with
        | [] -> copy first last
        | mutant :: others ->
            let from = lineStart + mutant.Span.Column
            let upTo = lineStart + mutant.Span.EndColumn

            let inside, after =
                others |> List.partition (fun m -> m.Span.Column < mutant.Span.EndColumn)

            let column () = result.Length - lineResult
            copy first from
            let start = column ()
            result.Append(switch mutant.Id) |> ignore
            let changed = column ()
            result.Append mutant.Replacement |> ignore
            let changedEnd = column ()
            result.Append ") else (" |> ignore
            render lineStart lineResult from upTo inside
            result.Append "))" |> ignore

            placed.Add
                {
                    Id = mutant.Id
                    Line = mutant.Span.Line
                    Whole = start, column ()
                    Changed = changed, changedEnd
                }

            render lineStart lineResult upTo last after

    let ofLine =
        mutants
        |> List.filter (fun m -> m.Status = Pending)
        // The outer one first.
        |> List.sortBy (fun m -> m.Span.Column, -m.Span.EndColumn, m.Id)
        |> List.groupBy _.Span.Line
        |> Map.ofList

    for line in 1 .. starts.Length do
        let first = starts[line - 1]
        let last = if line < starts.Length then starts[line] else text.Length

        ofLine
        |> Map.tryFind line
        |> Option.defaultValue []
        |> render first result.Length first last

    result.ToString(), List.ofSeq placed

/// The mutants that caused errors of the compiler, given as lines from 1 and columns from 0 in one rewritten file. It
/// never is empty when the file has mutants, so that a build without errors comes nearer each time.
let blame (placed: Placed list) (errors: (int * int) list) : Set<int> =
    let contains column (first, last) = first <= column && column < last

    // Such an error can only be of that mutant. It can cause others in the original next to it, and in mutants there.
    let inChanged =
        [
            for line, column in errors do
                for p in placed do
                    if p.Line = line && contains column p.Changed then
                        p.Id
        ]

    let innermost =
        lazy
            [
                for line, column in errors do
                    match placed |> List.filter (fun p -> p.Line = line && contains column p.Whole) with
                    | [] -> ()
                    | around -> (around |> List.minBy (fun p -> snd p.Whole - fst p.Whole)).Id
            ]

    // Such as the name of a value whose type became too general.
    let onLine =
        lazy
            [
                for p in placed do
                    if errors |> List.exists (fun (line, _) -> line = p.Line) then
                        p.Id
            ]

    if not inChanged.IsEmpty then
        Set.ofList inChanged
    elif not innermost.Value.IsEmpty then
        Set.ofList innermost.Value
    elif not onLine.Value.IsEmpty then
        Set.ofList onLine.Value
    else
        placed |> List.map _.Id |> Set.ofList

/// The source of the module with the switches. It has no warnings with any version of .NET that F# has.
let control =
    """// Added by fsmutate.
module FsMutateRuntime.Control

let private activeId =
    match System.Int32.TryParse(System.Environment.GetEnvironmentVariable "FSMUTATE_ACTIVE") with
    | true, id -> id
    | _ -> -1

// Only in a directory of fsmutate, which is in the one for temporary files. Everything else is refused.
let private coveragePath =
    match System.Environment.GetEnvironmentVariable "FSMUTATE_COVERAGE" with
    | null
    | "" -> ""
    | path ->
        let full = System.IO.Path.GetFullPath path
        let temporary = System.IO.Path.GetFullPath(System.IO.Path.GetTempPath())

        if full.StartsWith(System.IO.Path.Combine(temporary, "fsmutate-"), System.StringComparison.Ordinal) then
            full
        else
            ""

let private reached = System.Collections.Concurrent.ConcurrentDictionary<int, bool>()

do
    if coveragePath <> "" then
        System.AppDomain.CurrentDomain.ProcessExit.Add(fun _ ->
            // A new file for each program, as tests can start others. An existing one or a link is refused.
            let file = coveragePath + "." + System.Guid.NewGuid().ToString("N")
            use stream = new System.IO.FileStream(file, System.IO.FileMode.CreateNew)
            use writer = new System.IO.StreamWriter(stream)
            reached.Keys |> Seq.iter (fun id -> writer.WriteLine(string id)))

/// Whether a mutant is switched on. The `do` above runs because values of this file are used here.
let active (id: int) : bool =
    if coveragePath <> "" then
        reached.TryAdd(id, true) |> ignore

    id = activeId
"""

/// Those of some mutants that are inside of another one of them. Their errors can be consequences of the outer one.
let doubtful (placed: Placed list) (guilty: Set<int>) : Set<int> =
    let guilty = placed |> List.filter (fun p -> guilty.Contains p.Id)

    let isInside inner outer =
        inner.Id <> outer.Id
        && inner.Line = outer.Line
        && fst outer.Whole <= fst inner.Whole
        && snd inner.Whole <= snd outer.Whole

    guilty
    |> List.filter (fun p -> guilty |> List.exists (isInside p))
    |> List.map _.Id
    |> Set.ofList
