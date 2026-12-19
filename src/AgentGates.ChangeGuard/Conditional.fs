/// Chooses the symbols to define so that the parses of a file together see every `#if` branch.
/// Independent of the language. Conditions may nest deeply: call it on the parser thread.
module AgentGates.ChangeGuard.Conditional

open System

/// Most `#if`, `#elif` and `#else` branches in a file.
let maxBranches = 1_000

/// Most symbols that can decide about one branch; every combination of them may be tried.
let private maxBranchSymbols = 12

/// Most parses of one file.
let private maxParses = 16

/// Largest condition that a symbol defined in the file may stand for. Written out, it can double with
/// every `#define` that depends on an earlier one.
let private maxDefinitionSize = 10_000

/// The condition of an `#if` or `#elif`.
type Condition =
    | Constant of bool
    | Symbol of string
    | Not of Condition
    | And of Condition * Condition
    | Or of Condition * Condition
    | Equal of Condition * Condition
    /// All conditions have the given values.
    | Every of Requirement

/// What must hold for a branch to be compiled: conditions with their required values.
and Requirement = (Condition * bool) list

/// A directive that decides what is compiled, also in code that is inactive itself.
type Directive =
    | If of Condition
    | Elif of Condition
    | Else
    | EndIf
    /// `#define` in the file; from there on the symbol is defined.
    | Define of string
    /// `#undef` in the file.
    | Undefine of string

let rec private isTrue (symbols: Set<string>) (condition: Condition) : bool =
    match condition with
    | Constant value -> value
    | Symbol name -> symbols.Contains name
    | Not a -> not (isTrue symbols a)
    | And(a, b) -> isTrue symbols a && isTrue symbols b
    | Or(a, b) -> isTrue symbols a || isTrue symbols b
    | Equal(a, b) -> isTrue symbols a = isTrue symbols b
    | Every requirement -> isCompiled symbols requirement

/// Whether a branch is compiled when these symbols are defined.
and isCompiled (symbols: Set<string>) (requirement: Requirement) : bool =
    requirement
    |> List.forall (fun (condition, value) -> isTrue symbols condition = value)

let private symbolsIn (requirement: Requirement) : Set<string> =
    let rec collect found condition =
        match condition with
        | Constant _ -> found
        | Symbol name -> Set.add name found
        | Not a -> collect found a
        | And(a, b)
        | Or(a, b)
        | Equal(a, b) -> collect (collect found a) b
        | Every requirement -> collectAll found requirement

    and collectAll found requirement =
        requirement
        |> List.fold (fun found (condition, _) -> collect found condition) found

    collectAll Set.empty requirement

/// The condition with the symbols that the file itself defines or undefines replaced by what they
/// stand for at this point.
let rec private resolve (known: Map<string, Condition>) (condition: Condition) : Condition =
    match condition with
    | _ when known.IsEmpty -> condition
    | Constant _ -> condition
    | Symbol name -> known |> Map.tryFind name |> Option.defaultValue condition
    | Not a -> Not(resolve known a)
    | And(a, b) -> And(resolve known a, resolve known b)
    | Or(a, b) -> Or(resolve known a, resolve known b)
    | Equal(a, b) -> Equal(resolve known a, resolve known b)
    | Every requirement ->
        requirement
        |> List.map (fun (condition, value) -> resolve known condition, value)
        |> Every

let private isTooLarge (condition: Condition) : bool =
    let mutable size = 0

    // Stops at the limit, so it is cheap however large the condition is.
    let rec visit condition =
        size <- size + 1

        if size <= maxDefinitionSize then
            match condition with
            | Constant _
            | Symbol _ -> ()
            | Not a -> visit a
            | And(a, b)
            | Or(a, b)
            | Equal(a, b) ->
                visit a
                visit b
            | Every requirement ->
                for (condition, _) in requirement do
                    visit condition

    visit condition
    size > maxDefinitionSize

/// What every branch requires, in source order. All directives must be given, also inactive ones.
/// None when the `#define` and `#undef` directives are too complex to follow.
let branches (directives: Directive list) : Requirement list option =
    /// `before` is what the enclosing branches require and that earlier branches were not taken,
    /// `current` what the branch at this point requires.
    let rec next directives (groups: struct (Requirement * Requirement) list) known found =
        let around =
            match groups with
            | struct (_, current) :: _ -> current
            | [] -> []

        /// What a symbol stands for when the current branch sets it to `value`.
        let definition name value =
            let before = known |> Map.tryFind name |> Option.defaultValue (Symbol name)

            match around, value with
            | [], _ -> Constant value
            | _, true -> Or(before, Every around)
            | _, false -> And(before, Not(Every around))

        match directives, groups with
        | If condition :: rest, _ ->
            let condition = resolve known condition
            let branch = (condition, true) :: around
            next rest (struct ((condition, false) :: around, branch) :: groups) known (branch :: found)
        | Elif condition :: rest, struct (before, _) :: outer ->
            let condition = resolve known condition
            let branch = (condition, true) :: before
            next rest (struct ((condition, false) :: before, branch) :: outer) known (branch :: found)
        | Else :: rest, struct (before, _) :: outer ->
            next rest (struct (before, before) :: outer) known (before :: found)
        | EndIf :: rest, _ :: outer -> next rest outer known found
        | (Define name | Undefine name as directive) :: rest, _ ->
            let condition = definition name directive.IsDefine

            if isTooLarge condition then
                None
            else
                next rest groups (Map.add name condition known) found
        // Unbalanced directives are a syntax error.
        | _ :: rest, [] -> next rest [] known found
        | [], _ -> Some(List.rev found)

    next directives [] Map.empty []

/// Which symbols to define in each parse, so that every branch that can be compiled is seen in at
/// least one; None when that takes too much. Branches that no set of symbols reaches are left out:
/// no project can compile them. `usual` is the first set, and its symbols are only left undefined
/// for branches that need it.
let configurations (usual: Set<string>) (all: Requirement list) : Set<string> list option =
    /// Adds a configuration for each branch that none reaches yet.
    let rec cover chosen remaining =
        match remaining with
        | _ when List.length chosen > maxParses -> None
        | [] -> Some(List.rev chosen)
        | requirement :: rest when chosen |> List.exists (fun c -> isCompiled c requirement) -> cover chosen rest
        | requirement :: rest ->
            let symbols = Set.difference (symbolsIn requirement) usual |> Set.toArray

            if symbols.Length > maxBranchSymbols then
                None
            else
                Seq.allPairs (List.distinct [ usual; Set.empty ]) (seq { 0 .. (1 <<< symbols.Length) - 1 })
                |> Seq.map (fun (start, bits) ->
                    symbols
                    |> Seq.indexed
                    |> Seq.filter (fun (i, _) -> bits &&& (1 <<< i) <> 0)
                    |> Seq.fold (fun defined (_, symbol) -> Set.add symbol defined) start)
                |> Seq.tryFind (fun configuration -> isCompiled configuration requirement)
                |> function
                    | Some configuration -> cover (configuration :: chosen) rest
                    | None -> cover chosen rest

    if all.IsEmpty then
        Some [ usual ]
    elif all.Length > maxBranches then
        None
    else
        let everything = all |> Seq.map symbolsIn |> Set.unionMany |> Set.union usual
        // With everything defined, one more parse usually covers the rest.
        cover (List.distinct [ everything; usual ]) all
