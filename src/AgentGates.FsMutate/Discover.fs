/// Finds the mutants of files. Pure: source text to mutants, without types.
module AgentGates.FsMutate.Discover

open System
open System.Text.RegularExpressions
open System.Threading
open System.Threading.Tasks
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Diagnostics
open FSharp.Compiler.Syntax
open FSharp.Compiler.Text
open AgentGates.FsMutate.Model
open AgentGates.FsMutate.Mutators

/// An `if` around an expression on several lines would move its first line, which the offside rule can refuse.
let multiLine = Ignored "multi-line"

/// Longest expression that is changed, in characters. Each mutant has its text twice, so that thousands of operators
/// on one line would need far too much.
let private maxLength = 2_000

/// Most of an expression that is shown when it is not changed.
let private maxShown = 200

let private tooLong = Ignored "too long"

/// Most mutants on one line. They are in each other, and the compiler has a limit for that.
let private maxOnLine = 100

let private tooMany = Ignored "too many on the line"

/// How long a file can take. Only one that was made for it needs more than a few seconds.
let private timeLimit = TimeSpan.FromMinutes 1.0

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
            // The second side of an operator, or not the first argument, which a method does not have.
            | SynExpr.App _, _ -> false
            | _, Some(qualifier, name) ->
                flag = ExprAtomicFlag.Atomic
                || Char.IsUpper(name, 0)
                // A method of a value, such as `list.exists (item = x)`.
                || (qualifier <> "" && not (Char.IsUpper(qualifier, 0)))
            | _, None -> true
        | SyntaxNode.SynExpr(SynExpr.New _) :: _
        | SyntaxNode.SynExpr(SynExpr.ObjExpr _) :: _
        | SyntaxNode.SynMemberDefn _ :: _ -> true
        | _ -> false

    match expr with
    | Infix(operator, (SynExpr.Ident _ | SynExpr.LongIdent(isOptional = true))) when source operator.Range = "=" ->
        match path with
        | SyntaxNode.SynExpr(SynExpr.Tuple _) :: SyntaxNode.SynExpr(SynExpr.Paren _) :: rest
        | SyntaxNode.SynExpr(SynExpr.Paren _) :: rest -> isCall rest
        | _ -> false
    | _ -> false

/// Types that are worked out where the function is used, as in `^T` or `'T: (member Name: string)`.
let private resolvedByCaller =
    Regex(
        @"\^[A-Za-z_]|:\s*(\(\s*)?(static\s+)?member\b",
        RegexOptions.CultureInvariant ||| RegexOptions.NonBacktracking
    )

/// Where changes are left out.
type private Closed =
    | ForAll
    /// The compiler can work out which operators the types of an inline function need, so that another operator would
    /// break the code that calls it.
    | ForArith

/// What is left out in a node and everything in it.
let private closedBy (source: Source) (node: SyntaxNode) : Closed option =
    match node with
    | SyntaxNode.SynExpr(SynExpr.Quote _)
    // Quotes are not always allowed in its parts.
    | SyntaxNode.SynExpr(SynExpr.InterpolatedString _) -> Some ForAll
    | SyntaxNode.SynExpr(SynExpr.App(funcExpr = f; argExpr = SynExpr.ComputationExpr _)) ->
        nameOf f
        |> Option.filter (fun (_, name) -> name = "query")
        |> Option.map (fun _ -> ForAll)
    | SyntaxNode.SynBinding(SynBinding(isInline = isInline; attributes = attributes) as binding) ->
        let isLiteral =
            attributes
            |> List.collect _.Attributes
            |> List.exists (fun attribute ->
                let (SynLongIdent(id = names)) = attribute.TypeName

                match List.tryLast names with
                | Some name -> name.idText = "Literal" || name.idText = "LiteralAttribute"
                | None -> false)

        if
            isLiteral
            || (isInline && resolvedByCaller.IsMatch(source binding.RangeOfBindingWithRhs))
        then
            Some ForAll
        elif isInline then
            Some ForArith
        else
            None
    | _ -> None

/// Removes what is inside of others. Parts of a tree are either in each other or apart, so with both in the order of
/// their beginnings, only the end that is furthest away counts.
let private outside (closed: range list) (rangeOf: 'a -> range) (items: 'a list) : 'a list =
    let start (range: range) = range.StartLine, range.StartColumn
    let finish (range: range) = range.EndLine, range.EndColumn

    let rec go (closed: range list) furthest items kept =
        match closed, items with
        | _, [] -> List.rev kept
        | first :: rest, item :: _ when start first <= start (rangeOf item) ->
            go rest (max furthest (finish first)) items kept
        | _, item :: more ->
            go
                closed
                furthest
                more
                (if finish (rangeOf item) <= furthest then
                     kept
                 else
                     item :: kept)

    go (List.sortBy start closed) (0, 0) (List.sortBy (rangeOf >> start) items) []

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

/// The names of what is around a node, from the outside.
let private symbolOf (path: SyntaxNode list) : string =
    let join (ids: LongIdent) =
        ids |> List.map _.idText |> String.concat "."

    let rec nameOfPattern pattern =
        match pattern with
        | SynPat.Named(ident = SynIdent(id, _)) -> id.idText
        // Of a member without the name for the object, which says nothing.
        | SynPat.LongIdent(longDotId = ids) -> (List.last ids.LongIdent).idText
        | SynPat.Typed(pat = inner)
        | SynPat.Attrib(pat = inner)
        | SynPat.Paren(pat = inner) -> nameOfPattern inner
        | _ -> ""

    // Most of a long path are expressions.
    path
    |> List.choose (fun node ->
        match node with
        | SyntaxNode.SynBinding(SynBinding(headPat = pattern)) -> Some(nameOfPattern pattern)
        | SyntaxNode.SynTypeDefn(SynTypeDefn(typeInfo = SynComponentInfo(longId = ids)))
        | SyntaxNode.SynModule(SynModuleDecl.NestedModule(moduleInfo = SynComponentInfo(longId = ids)))
        | SyntaxNode.SynModuleOrNamespace(SynModuleOrNamespace(longId = ids)) -> Some(join ids)
        | _ -> None)
    |> List.filter (fun name -> name <> "")
    |> List.rev
    |> String.concat "."

/// The changes of a node, as its range, the mutator and the new text.
let private changesAt (mutators: Mutator list) (source: Source) (path: SyntaxNode list) (node: SyntaxNode) =
    match node with
    | SyntaxNode.SynExpr expr ->
        [
            for mutator in mutators do
                match mutator.Mutate source expr with
                | Some _ when mutator.Id = textId && isFormat path -> ()
                | Some _ when mutator.Id = compareId && isNamedArgument source path expr -> ()
                | Some replacement -> expr.Range, mutator.Id, replacement
                | None -> ()
        ]
    | SyntaxNode.SynMatchClause(SynMatchClause(whenExpr = Some condition)) when
        mutators |> List.exists (fun mutator -> mutator.Id = guardId)
        ->
        match condition with
        | SynExpr.Const(SynConst.Bool true, _) -> []
        | _ -> [ condition.Range, guardId, "true" ]
    | _ -> []

let private ofFile (mutators: Mutator list) (defines: string list) (file: string, text: string) =
    parse defines file text
    |> Result.map (fun tree ->
        let starts = lineStarts text
        let source (range: range) = textOf text starts (spanOf range)

        let lengthOf (range: range) =
            starts[range.EndLine - 1] + range.EndColumn
            - starts[range.StartLine - 1]
            - range.StartColumn

        // Without the text of what is too long anyway: with thousands of operators in each other, that would be the
        // same text thousands of times.
        let shortSource (range: range) =
            if lengthOf range > maxLength then "" else source range

        let found, closed =
            (([], []), tree)
            ||> ParsedInput.fold (fun (found, closed) path node ->
                let closed =
                    match closedBy source node with
                    | Some what -> (what, node.Range) :: closed
                    | None -> closed

                let changes =
                    changesAt mutators shortSource path node
                    |> List.map (fun (range, mutator, replacement) -> range, mutator, replacement, path)

                changes @ found, closed)

        let rangesOf what =
            closed |> List.filter (fst >> (=) what) |> List.map snd

        let rangeOf (range: range, _, _, _) = range

        let arithmetic, others =
            found |> List.partition (fun (_, mutator, _, _) -> mutator = arithId)

        (outside (rangesOf ForArith) rangeOf arithmetic) @ others
        |> outside (rangesOf ForAll) rangeOf
        |> List.map (fun (range, mutator, replacement, path) ->
            let status =
                if range.StartLine <> range.EndLine then multiLine
                elif lengthOf range > maxLength then tooLong
                else Pending

            {
                Id = 0
                File = file
                Span = spanOf range
                Mutator = mutator
                Symbol = if status = Pending then symbolOf path else ""
                Original =
                    if status = Pending || lengthOf range <= maxShown then
                        source range
                    else
                        text.Substring(starts[range.StartLine - 1] + range.StartColumn, maxShown) + "…"
                Replacement = if status = Pending then replacement else ""
                Status = status
            })
        // The outer one first.
        |> List.sortBy (fun m -> m.Span.Line, m.Span.Column, -m.Span.EndLine, -m.Span.EndColumn, m.Mutator)
        |> List.groupBy _.Span.Line
        |> List.collect (fun (_, mutants) ->
            mutants
            |> List.mapi (fun i m ->
                if i >= maxOnLine && m.Status = Pending then
                    { m with
                        Status = tooMany
                        Replacement = ""
                    }
                else
                    m)))

/// Enough for expressions that are nested deeply.
let private stackSize = 256 * 1024 * 1024

/// Runs work that cannot be stopped itself. Its thread does not keep the program from ending.
let private onLargeStack (cancel: CancellationToken) (work: unit -> 'a) : 'a option =
    let finished = TaskCompletionSource<'a>()

    let body () =
        try
            finished.SetResult(work ())
        with e ->
            finished.SetException e

    Thread(body, stackSize, IsBackground = true).Start()

    if finished.Task.Wait(int timeLimit.TotalMilliseconds, cancel) then
        Some(finished.Task.GetAwaiter().GetResult())
    else
        None

/// The mutants of files, given with their paths and texts, in the order of the files and of the places in them. The
/// same input always gives the same mutants with the same numbers.
let run
    (cancel: CancellationToken)
    (mutators: Mutator list)
    (defines: string list)
    (files: (string * string) list)
    : Result<Mutant list, string> =
    let ofFile (path, text) =
        cancel.ThrowIfCancellationRequested()

        onLargeStack cancel (fun () -> ofFile mutators defines (path, text))
        |> Option.defaultValue (Error $"{path} takes longer than {timeLimit.TotalSeconds} seconds")

    (Ok [], files)
    ||> List.fold (fun found file ->
        found
        |> Result.bind (fun found -> ofFile file |> Result.map (fun more -> more :: found)))
    |> Result.map (fun found ->
        found
        |> List.rev
        |> List.concat
        |> List.mapi (fun i mutant -> { mutant with Id = i }))
