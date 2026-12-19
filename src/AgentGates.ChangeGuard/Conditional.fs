/// Finds the sets of symbols that a file must be parsed with, so that every combination of `#if`
/// branches that a compiler can see is scanned. Independent of the language. Conditions may nest
/// deeply: call it on the parser thread.
module AgentGates.ChangeGuard.Conditional

open System
open System.Collections.Generic
open System.Text
open System.Threading
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.Scanning

/// Most `#if`, `#elif` and `#else` branches in a file.
let private maxBranches = 1_000

/// Most symbols that the conditions of a file test. The search for combinations can double with each,
/// also when it finds few, but then the time limit of the scan ends it. Enough for an `#elif` chain
/// over many target frameworks.
let private maxSymbols = 32

/// Most combinations of branches, and so most parses of one file.
let private maxCombinations = 256

/// Largest condition, in nodes, after symbols that the file defines are replaced by what they stand
/// for. It can double with every `#define` that depends on an earlier one.
let private maxConditionSize = 10_000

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

/// What must hold for a branch to be compiled: conditions with their required values, the innermost first.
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

/// A directive as one parse saw it.
type Seen =
    {
        /// Where it is, as an offset or a line.
        Position: int
        Directive: Directive
        /// For a branch, whether the parser compiled it, if it tells.
        IsTaken: bool option
    }

/// A set of symbols, and which branches of the file are compiled with it.
type private Combination =
    {
        Symbols: Set<string>
        Taken: bool list
    }

// ---- Conditions ----

/// The value of a condition when not all symbols are decided yet. A struct, because the search for
/// combinations makes many millions of them.
[<Struct>]
type private Value =
    | Known of value: bool
    /// The value depends on this symbol, and maybe on others.
    | Undecided of symbol: string

let rec private evaluate (decided: string -> Value) (condition: Condition) : Value =
    match condition with
    | Constant value -> Known value
    | Symbol name -> decided name
    | Not a ->
        match evaluate decided a with
        | Known value -> Known(not value)
        | undecided -> undecided
    | And(a, b) ->
        match evaluate decided a with
        | Known false -> Known false
        | Known true -> evaluate decided b
        | Undecided _ when evaluate decided b = Known false -> Known false
        | undecided -> undecided
    | Or(a, b) ->
        match evaluate decided a with
        | Known true -> Known true
        | Known false -> evaluate decided b
        | Undecided _ when evaluate decided b = Known true -> Known true
        | undecided -> undecided
    | Equal(a, b) ->
        match evaluate decided a, evaluate decided b with
        | Known x, Known y -> Known((x = y))
        | Known _, undecided
        | undecided, _ -> undecided
    | Every requirement -> evaluateAll decided requirement

and private evaluateAll decided requirement =
    requirement
    |> List.fold
        (fun value (condition, expected) ->
            if value = Known false then
                value
            else
                match evaluate decided condition with
                | Known actual when actual <> expected -> Known false
                | Known _ -> value
                | undecided -> undecided)
        (Known true)

/// The symbols in a condition; None when it is larger than `maxConditionSize`.
let private symbolsIn (condition: Condition) : Set<string> option =
    let symbols = HashSet<string>()

    /// The size left after this condition; negative at the limit, where the search stops.
    let rec visit left condition =
        if left <= 0 then
            -1
        else
            match condition with
            | Constant _ -> left - 1
            | Symbol name ->
                symbols.Add name |> ignore
                left - 1
            | Not a -> visit (left - 1) a
            | And(a, b)
            | Or(a, b)
            | Equal(a, b) -> visit (visit (left - 1) a) b
            | Every requirement ->
                requirement
                |> List.fold (fun left (condition, _) -> visit left condition) (left - 1)

    if visit maxConditionSize condition < 0 then
        None
    else
        Some(Set.ofSeq symbols)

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

// ---- Combinations ----

/// What every branch requires, in source order, and the symbols that decide about them; None when
/// a condition is too large.
let private branches
    (cancellation: CancellationToken)
    (directives: Directive list)
    : (Requirement list * Set<string>) option =
    /// `before` is what the enclosing branches require and that earlier branches were not taken,
    /// `current` what the branch at this point requires.
    let rec next directives (groups: struct (Requirement * Requirement) list) known symbols found =
        cancellation.ThrowIfCancellationRequested()

        let around =
            match groups with
            | struct (_, current) :: _ -> current
            | [] -> []

        /// Continues with a branch under a condition. `outer` are the groups around it.
        let branch condition before outer rest =
            let condition = resolve known condition

            match symbolsIn condition with
            | None -> None
            | Some more ->
                let requirement = (condition, true) :: before
                let group = struct ((condition, false) :: before, requirement)
                next rest (group :: outer) known (Set.union symbols more) (requirement :: found)

        /// Continues after the current branch set a symbol to `value`.
        let set name value rest =
            let before = known |> Map.tryFind name |> Option.defaultValue (Symbol name)

            let after =
                match around, value with
                | [], _ -> Constant value
                | _, true -> Or(before, Every around)
                | _, false -> And(before, Not(Every around))

            match symbolsIn after with
            | None -> None
            | Some _ -> next rest groups (Map.add name after known) symbols found

        match directives, groups with
        | If condition :: rest, _ -> branch condition around groups rest
        | Elif condition :: rest, struct (before, _) :: outer -> branch condition before outer rest
        | Else :: rest, struct (before, _) :: outer ->
            next rest (struct (before, before) :: outer) known symbols (before :: found)
        | EndIf :: rest, _ :: outer -> next rest outer known symbols found
        | Define name :: rest, _ -> set name true rest
        | Undefine name :: rest, _ -> set name false rest
        // Unbalanced directives are a syntax error.
        | _ :: rest, [] -> next rest [] known symbols found
        | [], _ -> Some(List.rev found, symbols)

    next directives [] Map.empty Set.empty []

/// Every combination of branches that some set of symbols compiles, once, starting with the one for
/// the set `usual`; None when there are too many. Two sets that compile the same branches give the
/// compiler the same text, so one of them is enough. Branches that no set reaches are in no
/// combination: no project can compile them.
let private combinations
    (cancellation: CancellationToken)
    (usual: Set<string>)
    (directives: Directive list)
    : Combination list option =
    let isBranch directive =
        match directive with
        | If _
        | Elif _
        | Else -> true
        | _ -> false

    /// Decides one symbol at a time, and only those that the next branch depends on.
    let search (requirements: Requirement list) =
        let isUsual name = Known(Set.contains name usual)

        let first =
            {
                Symbols = usual
                Taken = requirements |> List.map (fun r -> evaluateAll isUsual r = Known true)
            }

        /// .NET hashes only the start of a list, so equal combinations are found by text.
        let key taken =
            String.Join("", taken |> Seq.map (fun isTaken -> if isTaken then '1' else '0'))

        let found = List [ first ]
        let seen = HashSet [ key first.Taken ]
        let pending = Stack [ struct (Map.empty, requirements, []) ]

        let valueIn (decided: Map<string, bool>) name =
            match decided.TryGetValue name with
            | true, value -> Known value
            | _ -> Undecided name

        while pending.Count > 0 && found.Count <= maxCombinations do
            cancellation.ThrowIfCancellationRequested()
            let struct (decided: Map<string, bool>, requirements, taken) = pending.Pop()

            match requirements with
            | requirement :: rest ->
                match evaluateAll (valueIn decided) requirement with
                | Known value -> pending.Push(struct (decided, rest, value :: taken))
                | Undecided name ->
                    pending.Push(struct (Map.add name true decided, requirements, taken))
                    pending.Push(struct (Map.add name false decided, requirements, taken))
            | [] ->
                let taken = List.rev taken

                if seen.Add(key taken) then
                    let symbols = decided |> Map.toSeq |> Seq.filter snd |> Seq.map fst |> Set.ofSeq

                    found.Add { Symbols = symbols; Taken = taken }

        if found.Count > maxCombinations then
            None
        else
            Some(List.ofSeq found)

    if directives |> Seq.filter isBranch |> Seq.length > maxBranches then
        None
    else
        match branches cancellation directives with
        | Some(requirements, symbols) when symbols.Count <= maxSymbols -> search requirements
        | _ -> None

// ---- Conditions as text ----

/// What is still to be written of a condition.
[<Struct>]
type private Piece =
    | Text of text: string
    | Part of part: Condition

/// Without recursion: a condition can be as deep as the file is long.
let private textOf (condition: Condition) : string =
    let sb = StringBuilder()
    let pending = Stack<Piece>([ Part condition ])

    let binary a operator b =
        for piece in [ Text ")"; Part b; Text operator; Part a; Text "(" ] do
            pending.Push piece

    while pending.Count > 0 do
        match pending.Pop() with
        | Text text -> sb.Append text |> ignore
        | Part condition ->
            match condition with
            | Constant value -> sb.Append(if value then "true" else "false") |> ignore
            | Symbol name -> sb.Append name |> ignore
            | Not a ->
                sb.Append '!' |> ignore
                pending.Push(Part a)
            | And(a, b) -> binary a " && " b
            | Or(a, b) -> binary a " || " b
            | Equal(a, b) -> binary a " == " b
            | Every requirement ->
                for condition, value in List.rev requirement do
                    pending.Push(Part(if value then condition else Not condition))
                    pending.Push(Text " ")

    boundSymbol (sb.ToString())

/// For a position in the file, the conditions of the branches around it, "" outside of `#if`. The same
/// conditions give the same text, whatever else is in the file.
let conditionAt (directives: Seen list) : int -> string =
    let join (a: string) (b: string) =
        if a = "" then b
        elif b = "" then a
        else boundSymbol (a + " && " + b)

    let starts = List<int>()
    let texts = List<string>()

    /// `groups` has, for each open `#if`, the text around it, that of "no earlier branch", and that
    /// of the current branch.
    let next (groups: struct (string * string * string) list) (seen: Seen) =
        let around =
            match groups with
            | struct (outer, _, current) :: _ -> join outer current
            | [] -> ""

        let branch condition outer earlier rest =
            let condition = textOf condition
            struct (outer, join earlier $"!({condition})", join earlier condition) :: rest

        let groups =
            match seen.Directive, groups with
            | If condition, _ -> branch condition around "" groups
            | Elif condition, struct (outer, earlier, _) :: rest -> branch condition outer earlier rest
            | Else, struct (outer, earlier, _) :: rest -> struct (outer, earlier, earlier) :: rest
            | EndIf, _ :: rest -> rest
            | _ -> groups

        starts.Add seen.Position

        texts.Add(
            match groups with
            | struct (outer, _, current) :: _ -> join outer current
            | [] -> ""
        )

        groups

    directives |> List.fold next [] |> ignore

    fun position ->
        match firstIndex starts.Count (fun i -> starts[i] <= position) with
        | 0 -> ""
        | i -> texts[i - 1]

// ---- Scanning ----

/// Scans a file with every set of symbols that gives a different combination of branches. `parse`
/// returns the occurrences and all conditional directives of one parse, or why the file cannot be
/// scanned; `usual` are the symbols of the first one. `report` gets the occurrences.
let scanAll
    (cancellation: CancellationToken)
    (report: Occurrence list -> unit)
    (usual: Set<string>)
    (parse: Set<string> -> Result<Occurrence list * Seen list, FileScan>)
    : FileScan =
    let positions = List.map (fun seen -> seen.Position)

    // A string or comment that starts in one branch can hide directives, and with them code. Every
    // combination is parsed, so one of the parses then sees other directives than the first one.
    // Where the parser tells which branches it compiled, that is compared too: it checks this
    // module's reading of the conditions.
    let isAsExpected expected combination seen =
        let taken = seen |> List.choose (fun s -> s.IsTaken)

        positions seen = positions expected
        && (taken.IsEmpty || taken = combination.Taken)

    let malformed =
        skipped
            "#if directives are malformed, or hidden in a string or comment for some symbols; not scanned completely"

    let rec scanRest expected combinations =
        cancellation.ThrowIfCancellationRequested()

        match combinations with
        | [] -> emptyScan
        | combination :: rest ->
            match parse combination.Symbols with
            | Error result -> result
            | Ok(occurrences, seen) ->
                report occurrences

                if isAsExpected expected combination seen then
                    scanRest expected rest
                else
                    malformed

    match parse usual with
    | Error result -> result
    | Ok(occurrences, seen) ->
        report occurrences

        match combinations cancellation usual (seen |> List.map (fun s -> s.Directive)) with
        | Some(first :: rest) when isAsExpected seen first seen -> scanRest seen rest
        | Some _ -> malformed
        | None -> skipped "too many combinations of #if symbols; not scanned completely"
