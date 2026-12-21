/// The small changes. Each looks at one expression and does not know where it is; `Discover` leaves out the places
/// where nothing can be changed.
module AgentGates.FsMutate.Mutators

open FSharp.Compiler.Syntax
open FSharp.Compiler.Text

/// Gives the source of a range.
type Source = range -> string

/// A kind of change.
type Mutator =
    {
        Id: string
        IsDefault: bool
        /// The text that replaces an expression. None when this change is not possible there.
        Mutate: Source -> SynExpr -> string option
    }

/// The name of a function, with the one before it or "".
let nameOf (expr: SynExpr) : (string * string) option =
    match expr with
    | SynExpr.Ident name
    | SynExpr.TypeApp(expr = SynExpr.Ident name) -> Some("", name.idText)
    | SynExpr.LongIdent(longDotId = SynLongIdent(id = names))
    | SynExpr.TypeApp(expr = SynExpr.LongIdent(longDotId = SynLongIdent(id = names))) ->
        match List.rev names with
        | name :: qualifier :: _ -> Some(qualifier.idText, name.idText)
        | [ name ] -> Some("", name.idText)
        | [] -> None
    | _ -> None

/// A function with one argument, but not an operator: its name, itself and the argument.
let private (|Call|_|) (expr: SynExpr) =
    match expr with
    | SynExpr.App(isInfix = false; funcExpr = f; argExpr = argument) ->
        nameOf f |> Option.map (fun name -> name, f, argument)
    | _ -> None

/// An operator between two expressions: itself and the first one.
let (|Infix|_|) (expr: SynExpr) =
    match expr with
    | SynExpr.App(isInfix = false; funcExpr = SynExpr.App(isInfix = true; funcExpr = operator; argExpr = left)) ->
        Some(operator, left)
    | _ -> None

let private swapOperator (pairs: (string * string) list) (source: Source) (expr: SynExpr) =
    match expr with
    | Infix(operator, _) ->
        pairs
        |> List.collect (fun (a, b) -> [ a, b; b, a ])
        |> List.tryFind (fun (name, _) -> name = source operator.Range)
        |> Option.map (fun (_, other) ->
            let part first last =
                source (Range.mkRange expr.Range.FileName first last)

            part expr.Range.Start operator.Range.Start
            + other
            + part operator.Range.End expr.Range.End)
    | _ -> None

let private invertBool _ (expr: SynExpr) =
    match expr with
    | SynExpr.Const(SynConst.Bool value, _) -> Some(if value then "false" else "true")
    | _ -> None

let private dropNot (source: Source) (expr: SynExpr) =
    match expr with
    | Call(("", "not"), _, argument) -> Some(source argument.Range)
    | _ -> None

let private dropSome _ (expr: SynExpr) =
    match expr with
    | Call((("" | "Option"), "Some"), _, _) -> Some "None"
    | _ -> None

let private failResult _ (expr: SynExpr) =
    match expr with
    | Call((("" | "Result"), "Ok"), _, _) -> Some "Error Unchecked.defaultof<_>"
    | _ -> None

let private isCollection name =
    List.contains name [ "List"; "Seq"; "Array" ]

let private invertFilter (source: Source) (expr: SynExpr) =
    match expr with
    | Call((collection, "filter"), f, predicate) when isCollection collection ->
        Some $"{source f.Range} (({source predicate.Range}) >> not)"
    | _ -> None

let private invertIsEmpty (source: Source) (expr: SynExpr) =
    match expr with
    | Call((collection, "isEmpty"), _, _) when isCollection collection -> Some $"not ({source expr.Range})"
    | Call(("String", "IsNullOrEmpty"), _, _) -> Some $"not ({source expr.Range})"
    | _ -> None

let private emptyString _ (expr: SynExpr) =
    match expr with
    | SynExpr.Const(SynConst.String(text = text), _) when text <> "" -> Some "\"\""
    | _ -> None

/// The mutators that `Discover` has rules for.
let compareId = "compare"

let arithId = "arith"

let textId = "string"

/// The mutator for `when` in a `match`. `Discover` makes its mutants, because the condition can be any expression.
let guardId = "guard"

/// All of them, in the order of the documentation.
let all: Mutator list =
    let mutator id isDefault mutate =
        {
            Id = id
            IsDefault = isDefault
            Mutate = mutate
        }

    [
        mutator "bool" true invertBool
        mutator "not" true dropNot
        mutator compareId true (swapOperator [ "<", "<="; ">", ">="; "=", "<>" ])
        mutator "logic" true (swapOperator [ "&&", "||" ])
        mutator arithId true (swapOperator [ "+", "-"; "*", "/" ])
        mutator "option" true dropSome
        mutator "result" false failResult
        mutator guardId true (fun _ _ -> None)
        mutator "filter" true invertFilter
        mutator "isEmpty" true invertIsEmpty
        mutator textId true emptyString
    ]
