/// Finds the mutants of files. Pure: source text to mutants, without types.
module AgentGates.FsMutate.Discover

open System
open System.Text.RegularExpressions
open System.Threading
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text
open AgentGates.FsMutate.Model
open AgentGates.FsMutate.Mutators

/// An `if` around an expression on several lines would move its first line, which the offside rule can refuse.
let multiLine = Ignored "multi-line"

let private spanOf (range: range) : Span =
    {
        Line = range.StartLine
        Column = range.StartColumn
        EndLine = range.EndLine
        EndColumn = range.EndColumn
    }

/// Functions with a format, and the number of the argument that it is, from 0.
let private formats =
    Map.ofList
        [
            for name in [ "printf"; "printfn"; "sprintf"; "failwithf"; "eprintf"; "eprintfn" ] do
                name, 0

            for name in
                [
                    "fprintf"
                    "fprintfn"
                    "bprintf"
                    "kprintf"
                    "ksprintf"
                    "twprintf"
                    "twprintfn"
                ] do
                name, 1

            for name in [ "kbprintf"; "kfprintf"; "ktwprintf" ] do
                name, 2
        ]

/// The name of the function of a call, and how many arguments it has already.
let private headOf (expr: SynExpr) =
    let rec look expr count =
        match expr with
        | SynExpr.App(isInfix = false; funcExpr = f) -> look f (count + 1)
        | head -> nameOf head |> Option.map (fun (_, name) -> name, count)

    look expr 0

/// Whether a text is the format of a function such as `printfn`. The compiler has to see it there.
let rec private isFormat (path: SyntaxNode list) : bool =
    match path with
    | SyntaxNode.SynExpr(SynExpr.Paren _) :: rest -> isFormat rest
    | SyntaxNode.SynExpr(SynExpr.App(isInfix = false; funcExpr = f)) :: _ ->
        match headOf f with
        | Some(name, count) -> formats.TryFind name = Some count
        | None -> false
    | _ -> false

/// Whether `a = b` can be a named argument, as in `Person(Name = "x")` or `Circle (radius = 1)`: the tree is the same
/// for both. Without a type, everything counts that looks like a method or a case, so a comparison there is left out.
let private isNamedArgument (source: Source) (path: SyntaxNode list) (expr: SynExpr) : bool =
    let isCall path =
        match path with
        | SyntaxNode.SynExpr(SynExpr.App(flag = flag; isInfix = false; funcExpr = f)) :: _ ->
            match f, nameOf f with
            // The second side of an operator.
            | SynExpr.App(isInfix = true), _ -> false
            | _, Some(_, name) -> flag = ExprAtomicFlag.Atomic || Char.IsUpper(name, 0)
            | _, None -> true
        | SyntaxNode.SynExpr(SynExpr.New _) :: _
        | SyntaxNode.SynExpr(SynExpr.ObjExpr _) :: _
        | SyntaxNode.SynMemberDefn _ :: _ -> true
        | _ -> false

    match expr with
    | Infix(operator, SynExpr.Ident _) when source operator.Range = "=" ->
        match path with
        | SyntaxNode.SynExpr(SynExpr.Tuple _) :: SyntaxNode.SynExpr(SynExpr.Paren _) :: rest
        | SyntaxNode.SynExpr(SynExpr.Paren _) :: rest -> isCall rest
        | _ -> false
    | _ -> false

/// Types that are worked out where the function is used, as in `^T` or `'T: (member Name: string)`.
let private resolvedByCaller =
    Regex(@"\^[A-Za-z_]|:\s*\(?\s*(static\s+)?member\b", RegexOptions.CultureInvariant)

/// Whether nothing can be changed anywhere in a node.
let private isClosed (source: Source) (node: SyntaxNode) : bool =
    match node with
    | SyntaxNode.SynExpr(SynExpr.Quote _)
    // Quotes are not always allowed in its parts.
    | SyntaxNode.SynExpr(SynExpr.InterpolatedString _) -> true
    | SyntaxNode.SynExpr(SynExpr.App(funcExpr = f; argExpr = SynExpr.ComputationExpr _)) ->
        nameOf f |> Option.exists (fun (_, name) -> name = "query")
    | SyntaxNode.SynBinding(SynBinding(isInline = isInline; attributes = attributes) as binding) ->
        let isLiteral =
            attributes
            |> List.collect _.Attributes
            |> List.exists (fun attribute ->
                let (SynLongIdent(id = names)) = attribute.TypeName

                match List.tryLast names with
                | Some name -> name.idText = "Literal" || name.idText = "LiteralAttribute"
                | None -> false)

        isLiteral
        || (isInline && resolvedByCaller.IsMatch(source binding.RangeOfBindingWithRhs))
    | _ -> false

let private checker = lazy (FSharpChecker.Create())

let private parse (defines: string list) (path: string) (text: string) : Result<ParsedInput, string> =
    let options =
        { FSharpParsingOptions.Default with
            SourceFiles = [| path |]
            ConditionalDefines = defines
        }

    let result =
        checker.Value.ParseFile(path, SourceText.ofString text, options, cache = false)
        |> Async.RunSynchronously

    if result.ParseHadErrors then
        let first =
            result.Diagnostics
            |> Array.tryFind (fun d -> d.Severity = FSharpDiagnosticSeverity.Error)
            |> Option.map (fun d -> $"{path}:{d.StartLine}: {d.Message}")

        Error(first |> Option.defaultValue $"{path} cannot be parsed")
    else
        Ok result.ParseTree

/// The changes that are possible at a node, as its range, the mutator and the new text.
let private changesAt (mutators: Mutator list) (source: Source) (path: SyntaxNode list) (node: SyntaxNode) =
    let found =
        match node with
        | SyntaxNode.SynExpr expr ->
            [
                for mutator in mutators do
                    match mutator.Mutate source expr with
                    | Some _ when mutator.Id = "string" && isFormat path -> ()
                    | Some _ when mutator.Id = "compare" && isNamedArgument source path expr -> ()
                    | Some replacement -> expr.Range, mutator.Id, replacement
                    | None -> ()
            ]
        | SyntaxNode.SynMatchClause(SynMatchClause(whenExpr = Some condition)) when
            mutators |> List.exists (fun mutator -> mutator.Id = guard)
            ->
            match condition with
            | SynExpr.Const(SynConst.Bool true, _) -> []
            | _ -> [ condition.Range, guard, "true" ]
        | _ -> []

    if found.IsEmpty || node :: path |> List.exists (isClosed source) then
        []
    else
        found

let private ofFile (mutators: Mutator list) (defines: string list) (path: string, text: string) =
    parse defines path text
    |> Result.map (fun tree ->
        let starts = lineStarts text
        let source (range: range) = textOf text starts (spanOf range)

        ([], tree)
        ||> ParsedInput.fold (fun found path node -> changesAt mutators source path node @ found)
        |> List.map (fun (range, mutator, replacement) ->
            {
                Id = 0
                File = path
                Span = spanOf range
                Mutator = mutator
                Original = source range
                Replacement = replacement
                Status =
                    if range.StartLine = range.EndLine then
                        Pending
                    else
                        multiLine
            })
        // The outer one first.
        |> List.sortBy (fun m -> m.Span.Line, m.Span.Column, -m.Span.EndLine, -m.Span.EndColumn, m.Mutator))

/// Enough for expressions that are nested deeply.
let private stackSize = 256 * 1024 * 1024

let private onLargeStack (work: unit -> 'a) : 'a =
    let mutable result = Error(InvalidOperationException "no result" :> exn)

    let thread =
        Thread(
            (fun () ->
                result <-
                    try
                        Ok(work ())
                    with e ->
                        Error e),
            stackSize
        )

    thread.Start()
    thread.Join()

    match result with
    | Ok value -> value
    | Error e -> raise e

/// The mutants of files, given with their paths and texts, in the order of the files and of the places in them. The
/// same input always gives the same mutants with the same numbers.
let run (mutators: Mutator list) (defines: string list) (files: (string * string) list) : Result<Mutant list, string> =
    onLargeStack (fun () ->
        (Ok [], files)
        ||> List.fold (fun found file ->
            found
            |> Result.bind (fun found -> ofFile mutators defines file |> Result.map (fun more -> more :: found))))
    |> Result.map (fun found ->
        found
        |> List.rev
        |> List.concat
        |> List.mapi (fun i mutant -> { mutant with Id = i }))
