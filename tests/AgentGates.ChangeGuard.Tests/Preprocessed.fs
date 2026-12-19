/// What a compiler sees of a source text with `#if`, worked out without the scanners: the reference
/// that their choice of parses is compared with.
module AgentGates.ChangeGuard.Tests.Preprocessed

open System
open System.Text
open Microsoft.CodeAnalysis
open Microsoft.CodeAnalysis.CSharp
open AgentGates.ChangeGuard.Model

let lines (parts: string list) = String.Join("\n", parts)

/// Every set of the symbols that the random files use.
let allSymbolSets =
    [
        []
        [ "A" ]
        [ "B" ]
        [ "C" ]
        [ "A"; "B" ]
        [ "A"; "C" ]
        [ "B"; "C" ]
        [ "A"; "B"; "C" ]
    ]

/// A C# text as Roslyn compiles it with these symbols: conditional directives and inactive code
/// become spaces, so positions stay the same.
let activeCSharp (symbols: string list) (source: string) : string =
    let options =
        CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Regular, symbols)

    let text = StringBuilder source

    let isRemoved (trivia: SyntaxTrivia) =
        match trivia.Kind() with
        | SyntaxKind.DisabledTextTrivia
        | SyntaxKind.IfDirectiveTrivia
        | SyntaxKind.ElifDirectiveTrivia
        | SyntaxKind.ElseDirectiveTrivia
        | SyntaxKind.EndIfDirectiveTrivia
        | SyntaxKind.DefineDirectiveTrivia
        | SyntaxKind.UndefDirectiveTrivia -> true
        | _ -> false

    for trivia in CSharpSyntaxTree.ParseText(source, options).GetRoot().DescendantTrivia() do
        if isRemoved trivia then
            for i in trivia.SpanStart .. trivia.Span.End - 1 do
                if not (SyntaxFacts.IsNewLine text[i]) then
                    text[i] <- ' '

    text.ToString()

/// An F# text as the compiler sees it. C# has the same conditions and directives, so Roslyn decides
/// which lines are active. For texts without directives in strings and comments.
let activeFSharp (symbols: string list) (source: string) : string =
    let sourceLines = source.Split '\n'
    let isDirective (line: string) = line.TrimStart().StartsWith '#'

    let active =
        sourceLines
        |> Array.map (fun line -> if isDirective line then line else ";")
        |> String.concat "\n"
        |> activeCSharp symbols

    Array.zip sourceLines (active.Split '\n')
    |> Array.map (fun (line, active) -> if active = ";" then line else "")
    |> String.concat "\n"

/// Fails unless a complete scan reports exactly what scanning the compiled text of every set of
/// symbols reports. `active` gives that text, and `identify` what makes occurrences equal.
let expectEveryCombination
    (identify: Occurrence -> 'Identity)
    (scan: string -> FileScan)
    (active: string list -> string -> string)
    (symbolSets: string list list)
    (source: string)
    =
    let reported text =
        (scan text).Occurrences
        |> List.filter (fun o -> not o.CountOnly)
        |> List.map identify
        |> Set.ofList

    let found = reported source
    let mutable possible = Set.empty

    // Most sets of symbols give the same text as another one.
    for symbols, text in
        symbolSets
        |> List.map (fun symbols -> symbols, active symbols source)
        |> List.distinctBy snd do
        let compiled = reported text

        if not (Set.isSubset compiled found) then
            failwith $"missed %A{Set.difference compiled found} with %A{symbols} in:\n{source}"

        possible <- Set.union possible compiled

    if not (Set.isSubset found possible) then
        failwith $"found what no set of symbols compiles, %A{Set.difference found possible}, in:\n{source}"

/// Random text with nested directives. `operators` are the binary ones, `piece` gives a line of code.
type RandomSource(random: Random, operators: string list, atoms: string list) =
    let pick (items: string list) = items[random.Next items.Length]

    let rec condition depth =
        match (if depth = 0 then 0 else random.Next 4) with
        | 1 -> $"!{condition (depth - 1)}"
        | 2
        | 3 -> $"({condition (depth - 1)} {pick operators} {condition (depth - 1)})"
        | _ -> pick atoms

    member _.Pick(items: string list) = pick items
    member _.Next(limit: int) = random.Next limit

    /// Some lines, part of them in directives nested at most this deep.
    member this.Block(depth: int, piece: unit -> string) : string list =
        [
            for _ in 1 .. random.Next(1, 4) do
                if depth = 0 || random.Next 2 = 0 then
                    piece ()
                else
                    "#if " + condition 2
                    yield! this.Block(depth - 1, piece)

                    if random.Next 3 = 0 then
                        "#elif " + condition 2
                        yield! this.Block(depth - 1, piece)

                    if random.Next 2 = 0 then
                        "#else"
                        yield! this.Block(depth - 1, piece)

                    "#endif"
        ]
