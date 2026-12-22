/// Measures the functions of C# code: cognitive complexity, nesting, parameters and length. It reads one file at a time
/// and needs no build. The score follows the paper "Cognitive Complexity" by G. Ann Campbell (SonarSource). Pure.
module AgentGates.Gate.CSharpComplexity

open System
open System.Collections.Generic
open System.Runtime.CompilerServices
open System.Threading
open Microsoft.CodeAnalysis
open Microsoft.CodeAnalysis.CSharp
open Microsoft.CodeAnalysis.CSharp.Syntax
open AgentGates.Core

/// A function, or something else with code of its own, with what was measured. Lambdas and local functions belong to
/// the one that they are in.
type Unit =
    {
        /// With the names of its types, shortened.
        Name: string
        Line: int
        Column: int
        Complexity: int
        /// What the complexity comes from, in the order of the code: a word for it, how much, and the line.
        Parts: (string * int * int) list
        /// How many statements that branch or repeat are in each other.
        Nesting: int
        /// 0 for a signature that is given by something else, such as that of an override.
        Parameters: int
        /// The lines with code.
        Length: int
    }

/// What a file has.
type Measured =
    {
        /// Whether a comment at its start says that a tool wrote it.
        IsGenerated: bool
        Units: Unit list
    }

/// Where a node is: the levels that make a branch cost more, and the statements around it that branch or repeat.
[<Struct>]
type private Depth = { Cost: int; Statements: int }

let private lineOf (node: SyntaxNodeOrToken) =
    node.GetLocation().GetLineSpan().StartLinePosition.Line + 1

/// What is in parentheses, as long as it is another part of the same kind of condition.
let rec private withoutParentheses (node: SyntaxNode) : SyntaxNode =
    match node with
    | :? ParenthesizedExpressionSyntax as p -> withoutParentheses p.Expression
    | :? ParenthesizedPatternSyntax as p -> withoutParentheses p.Pattern
    | _ -> node

/// Both sides of an operator, when the node is one: conditions, patterns and calculations.
let private operatorOf (node: SyntaxNode) : (SyntaxNode * SyntaxToken * SyntaxNode) option =
    match node with
    | :? BinaryExpressionSyntax as b -> Some(b.Left, b.OperatorToken, b.Right)
    | :? BinaryPatternSyntax as b -> Some(b.Left, b.OperatorToken, b.Right)
    | _ -> None

let private isLogical (token: SyntaxToken) =
    match token.Kind() with
    | SyntaxKind.AmpersandAmpersandToken
    | SyntaxKind.BarBarToken
    | SyntaxKind.AndKeyword
    | SyntaxKind.OrKeyword -> true
    | _ -> false

/// The conditions and operators of a condition, in the order of the code. A loop, because a long one is deep.
let private flatten (node: SyntaxNode) : SyntaxToken list * SyntaxNode list =
    let operators, leaves = List<SyntaxToken>(), List<SyntaxNode>()
    let waiting = Stack<SyntaxNodeOrToken>()
    waiting.Push(SyntaxNodeOrToken.op_Implicit node)

    while waiting.Count > 0 do
        let next = waiting.Pop()

        if next.IsToken then
            operators.Add(next.AsToken())
        else
            let node = next.AsNode()

            match operatorOf (withoutParentheses node) with
            | Some(left, token, right) when isLogical token ->
                waiting.Push(SyntaxNodeOrToken.op_Implicit right)
                waiting.Push(SyntaxNodeOrToken.op_Implicit token)
                waiting.Push(SyntaxNodeOrToken.op_Implicit left)
            | _ -> leaves.Add node

    List.ofSeq operators, List.ofSeq leaves

/// The complexity of some code. `isOwnCall` tells whether a call is one of the function itself.
type private Counter(cancellation: CancellationToken, isOwnCall: InvocationExpressionSyntax -> bool) =
    let parts = List<string * int * int>()
    let mutable nesting = 0
    let mutable isRecursive = false

    let add (what: string) (amount: int) (at: SyntaxToken) =
        parts.Add(what, amount, lineOf (SyntaxNodeOrToken.op_Implicit at))

    member _.Parts = List.ofSeq parts
    member _.Nesting = nesting

    member private this.VisitAll(depth: Depth, nodes: SyntaxNode seq) =
        for node in nodes do
            this.Visit(depth, node)

    /// A statement that branches or repeats.
    member private this.Enter(depth: Depth, what: string, at: SyntaxToken) : Depth =
        add what (1 + depth.Cost) at
        nesting <- max nesting (depth.Statements + 1)

        {
            Cost = depth.Cost + 1
            Statements = depth.Statements + 1
        }

    member private this.VisitIf(depth: Depth, statement: IfStatementSyntax) =
        let inside = this.Enter(depth, "if", statement.IfKeyword)
        let mutable current = statement

        while not (isNull current) do
            this.Visit(depth, current.Condition)
            this.Visit(inside, current.Statement)

            match current.Else with
            | null -> current <- null
            | other ->
                match other.Statement with
                | :? IfStatementSyntax as next ->
                    add "else if" 1 other.ElseKeyword
                    current <- next
                | statement ->
                    add "else" 1 other.ElseKeyword
                    this.Visit(inside, statement)
                    current <- null

    member private this.VisitCondition(depth: Depth, node: SyntaxNode) =
        let operators, leaves = flatten node
        let mutable before = SyntaxKind.None

        for token in operators do
            if token.Kind() <> before then
                add token.Text 1 token
                before <- token.Kind()

        this.VisitAll(depth, leaves)

    /// A calculation. A loop, because a long one is deep on the left.
    member private this.VisitOperator(depth: Depth, node: SyntaxNode) =
        let operands = Stack<SyntaxNode>()
        let mutable rest = node
        let mutable isDone = false

        while not isDone do
            match operatorOf rest with
            | Some(left, token, right) when not (isLogical token) ->
                operands.Push right
                rest <- left
            | _ ->
                operands.Push rest
                isDone <- true

        this.VisitAll(depth, operands)

    member this.Visit(depth: Depth, node: SyntaxNode) : unit =
        RuntimeHelpers.EnsureSufficientExecutionStack()
        cancellation.ThrowIfCancellationRequested()

        let deeper = { depth with Cost = depth.Cost + 1 }

        match node with
        | null -> ()
        | :? IfStatementSyntax as s -> this.VisitIf(depth, s)
        | :? SwitchStatementSyntax as s ->
            let inside = this.Enter(depth, "switch", s.SwitchKeyword)
            this.Visit(depth, s.Expression)
            this.VisitAll(inside, s.Sections |> Seq.cast)
        | :? SwitchExpressionSyntax as s ->
            add "switch" (1 + depth.Cost) s.SwitchKeyword
            this.Visit(depth, s.GoverningExpression)
            this.VisitAll(deeper, s.Arms |> Seq.cast)
        | :? ConditionalExpressionSyntax as s ->
            add "?:" (1 + depth.Cost) s.QuestionToken
            this.Visit(depth, s.Condition)
            this.Visit(deeper, s.WhenTrue)
            this.Visit(deeper, s.WhenFalse)
        | :? ForStatementSyntax as s -> this.VisitLoop(depth, "for", s.ForKeyword, s, s.Statement)
        | :? CommonForEachStatementSyntax as s -> this.VisitLoop(depth, "foreach", s.ForEachKeyword, s, s.Statement)
        | :? WhileStatementSyntax as s -> this.VisitLoop(depth, "while", s.WhileKeyword, s, s.Statement)
        | :? DoStatementSyntax as s -> this.VisitLoop(depth, "do", s.DoKeyword, s, s.Statement)
        | :? CatchClauseSyntax as s ->
            let inside = this.Enter(depth, "catch", s.CatchKeyword)
            this.VisitAll(inside, s.ChildNodes())
        | :? GotoStatementSyntax as s ->
            add "goto" 1 s.GotoKeyword
            this.VisitAll(depth, s.ChildNodes())
        | :? AnonymousFunctionExpressionSyntax
        | :? LocalFunctionStatementSyntax -> this.VisitAll(deeper, node.ChildNodes())
        | :? InvocationExpressionSyntax as call ->
            if not isRecursive && isOwnCall call then
                isRecursive <- true
                add "recursion" 1 (call.GetFirstToken())

            this.VisitAll(depth, node.ChildNodes())
        | _ ->
            match operatorOf node with
            | Some(_, token, _) when isLogical token -> this.VisitCondition(depth, node)
            | Some _ -> this.VisitOperator(depth, node)
            | None -> this.VisitAll(depth, node.ChildNodes())

    member private this.VisitLoop(depth: Depth, what, keyword, loop: SyntaxNode, body: StatementSyntax) =
        let inside = this.Enter(depth, what, keyword)

        for child in loop.ChildNodes() do
            this.Visit((if obj.ReferenceEquals(child, body) then inside else depth), child)

/// The lines that have a part of a token. Comments and empty lines have none.
let private linesOfCode (nodes: SyntaxNode list) : int =
    let lines = HashSet<int>()

    for node in nodes do
        for token in node.DescendantTokens() do
            if token.Span.Length > 0 then
                let span = token.GetLocation().GetLineSpan()

                for line in span.StartLinePosition.Line .. span.EndLinePosition.Line do
                    lines.Add line |> ignore

    lines.Count

/// Longest name of one thing, and most types in each other that are named. A file can have a very long name around
/// very many functions.
let private maxName, private maxTypes = 100, 8

/// A part of the code as a name, without the comments in it.
let private nameOf (tokens: SyntaxToken seq) : string =
    tokens
    |> Seq.truncate maxName
    |> Seq.map (fun token -> Text.shorten maxName token.Text)
    |> String.concat ""
    |> Text.shorten maxName

let private typeNames (node: SyntaxNode) : string list =
    node.Ancestors()
    |> Seq.choose (fun parent ->
        match parent with
        // A block of extensions has no name.
        | :? BaseTypeDeclarationSyntax as t when t.Identifier.Text <> "" -> Some(nameOf [ t.Identifier ])
        | _ -> None)
    |> Seq.truncate maxTypes
    |> List.ofSeq
    |> List.rev

let private hasModifier (kind: SyntaxKind) (modifiers: SyntaxTokenList) = modifiers.Any kind

/// The number of parameters that the author of the function chose.
let private chosenParameters
    (modifiers: SyntaxTokenList)
    (explicitInterface: ExplicitInterfaceSpecifierSyntax)
    (parameters: BaseParameterListSyntax)
    =
    if
        isNull parameters
        || not (isNull explicitInterface)
        || hasModifier SyntaxKind.OverrideKeyword modifiers
        || hasModifier SyntaxKind.ExternKeyword modifiers
    then
        0
    else
        parameters.Parameters.Count

/// Something to measure: its name, the token that has its place, its nodes with code, and its parameters.
type private Found =
    {
        Label: string
        At: SyntaxToken
        Nodes: SyntaxNode list
        Chosen: int
        IsOwnCall: InvocationExpressionSyntax -> bool
    }

let private notItself (_: InvocationExpressionSyntax) = false

let private callsMethod (method: MethodDeclarationSyntax) (call: InvocationExpressionSyntax) =
    let isName (name: SimpleNameSyntax) =
        name.Identifier.ValueText = method.Identifier.ValueText

    call.ArgumentList.Arguments.Count = method.ParameterList.Parameters.Count
    && (match call.Expression with
        | :? SimpleNameSyntax as name -> isName name
        | :? MemberAccessExpressionSyntax as access -> access.Expression :? ThisExpressionSyntax && isName access.Name
        | _ -> false)

let private propertyName (node: SyntaxNode) : string =
    match node with
    | :? PropertyDeclarationSyntax as p -> nameOf [ p.Identifier ]
    | :? EventDeclarationSyntax as e -> nameOf [ e.Identifier ]
    | _ -> "this[]"

let private methodName (node: BaseMethodDeclarationSyntax) : string * SyntaxToken * ExplicitInterfaceSpecifierSyntax =
    match node with
    | :? MethodDeclarationSyntax as m -> nameOf [ m.Identifier ], m.Identifier, m.ExplicitInterfaceSpecifier
    | :? ConstructorDeclarationSyntax as c -> nameOf [ c.Identifier ], c.Identifier, null
    | :? DestructorDeclarationSyntax as d -> $"~{nameOf [ d.Identifier ]}", d.TildeToken, null
    | :? OperatorDeclarationSyntax as o ->
        $"operator {o.OperatorToken.Text}", o.OperatorKeyword, o.ExplicitInterfaceSpecifier
    | :? ConversionOperatorDeclarationSyntax as o ->
        $"{o.ImplicitOrExplicitKeyword.Text} operator {nameOf (o.Type.DescendantTokens())}",
        o.OperatorKeyword,
        o.ExplicitInterfaceSpecifier
    | _ -> node.Kind().ToString(), node.GetFirstToken(), null

/// The primary constructor of a type. The data of a record are no parameters.
let private primaryConstructor (declared: TypeDeclarationSyntax) (chosen: ParameterListSyntax -> int) : Found list =
    let arguments: SyntaxNode list =
        match declared.BaseList with
        | null -> []
        | list ->
            list.Types
            |> Seq.choose (fun t ->
                match t with
                | :? PrimaryConstructorBaseTypeSyntax as t -> Some(t.ArgumentList :> SyntaxNode)
                | _ -> None)
            |> List.ofSeq

    let parameters = chosen declared.ParameterList

    if parameters = 0 && arguments.IsEmpty then
        []
    else
        let name = nameOf [ declared.Identifier ]

        [
            {
                Label = $"{name}.{name}"
                At = declared.Identifier
                Nodes = (declared.ParameterList :> SyntaxNode) :: arguments
                Chosen = parameters
                IsOwnCall = notItself
            }
        ]

/// Whether a member only says that another part of its type has the code.
let private isOnlyDeclared (modifiers: SyntaxTokenList) (body: SyntaxNode) (expression: SyntaxNode) =
    hasModifier SyntaxKind.PartialKeyword modifiers
    && isNull body
    && isNull expression

let private hasCode (accessor: AccessorDeclarationSyntax) =
    not (isNull accessor.Body && isNull accessor.ExpressionBody)

/// The units that a node is, without those in it. No code is in two of them.
let private unitsAt (node: SyntaxNode) : Found list =
    let one label at chosen (code: SyntaxNode) =
        {
            Label = label
            At = at
            Nodes = [ code ]
            Chosen = chosen
            IsOwnCall = notItself
        }

    match node with
    | :? BaseMethodDeclarationSyntax as m when isOnlyDeclared m.Modifiers m.Body m.ExpressionBody -> []
    | :? BaseMethodDeclarationSyntax as m ->
        let name, at, explicitInterface = methodName m

        let found =
            one name at (chosenParameters m.Modifiers explicitInterface m.ParameterList) m

        match m with
        | :? MethodDeclarationSyntax as method ->
            [
                { found with
                    IsOwnCall = callsMethod method
                }
            ]
        | _ -> [ found ]
    | :? AccessorDeclarationSyntax as a when hasCode a ->
        [ one $"{propertyName a.Parent.Parent}.{a.Keyword.Text}" a.Keyword 0 a ]
    | :? PropertyDeclarationSyntax as p ->
        let name = propertyName p

        [
            if not (isNull p.ExpressionBody) then
                one $"{name}.get" p.Identifier 0 p.ExpressionBody

            if not (isNull p.Initializer) then
                one name p.Identifier 0 p.Initializer
        ]
    | :? IndexerDeclarationSyntax as i ->
        let hasAccessorCode =
            not (isNull i.AccessorList) && i.AccessorList.Accessors |> Seq.exists hasCode

        [
            if hasAccessorCode || not (isOnlyDeclared i.Modifiers null i.ExpressionBody) then
                let chosen =
                    chosenParameters i.Modifiers i.ExplicitInterfaceSpecifier i.ParameterList

                one "this[]" i.ThisKeyword chosen i.ParameterList

            if not (isNull i.ExpressionBody) then
                one "this[].get" i.ThisKeyword 0 i.ExpressionBody
        ]
    | :? VariableDeclaratorSyntax as v when not (isNull v.Initializer) ->
        [ one (nameOf [ v.Identifier ]) v.Identifier 0 v ]
    | :? RecordDeclarationSyntax as r -> primaryConstructor r (fun _ -> 0)
    | :? ClassDeclarationSyntax
    | :? StructDeclarationSyntax ->
        primaryConstructor (node :?> TypeDeclarationSyntax) (fun list ->
            if isNull list then 0 else list.Parameters.Count)
    | _ -> []

/// Whether there can be units in a node. Not in the code of another one.
let private hasUnitsInside (node: SyntaxNode) =
    match node with
    | :? CompilationUnitSyntax
    | :? BaseNamespaceDeclarationSyntax
    | :? BaseTypeDeclarationSyntax
    | :? BasePropertyDeclarationSyntax
    | :? AccessorListSyntax
    | :? BaseFieldDeclarationSyntax
    | :? VariableDeclarationSyntax -> true
    | _ -> false

let private toUnit (cancellation: CancellationToken) (found: Found) : Unit =
    let counter = Counter(cancellation, found.IsOwnCall)

    for node in found.Nodes do
        counter.Visit({ Cost = 0; Statements = 0 }, node)

    let place = found.At.GetLocation().GetLineSpan().StartLinePosition

    {
        Name = typeNames found.At.Parent @ [ found.Label ] |> String.concat "."
        Line = place.Line + 1
        Column = place.Character + 1
        Complexity = counter.Parts |> List.sumBy (fun (_, amount, _) -> amount)
        Parts = counter.Parts
        Nesting = counter.Nesting
        Parameters = found.Chosen
        Length = linesOfCode (found.Nodes |> List.filter (isNull >> not))
    }

/// The compiler gives up on code that is nested too deeply, and leaves the rest out.
let private tooComplex = "CS8078"

/// Whether a comment before the code says that a tool wrote the file, as the compiler looks for it.
let private isGenerated (root: SyntaxNode) : bool =
    root.GetLeadingTrivia()
    |> Seq.exists (fun trivia ->
        match trivia.Kind() with
        | SyntaxKind.SingleLineCommentTrivia
        | SyntaxKind.MultiLineCommentTrivia ->
            let text = trivia.ToString()

            text.Contains("<auto-generated", StringComparison.Ordinal)
            || text.Contains("<autogenerated", StringComparison.Ordinal)
        | _ -> false)

/// The name of the statements at the top of a program.
let private topLevel = "<top-level>"

/// The units of the code that is there when these symbols are defined. One at a time: a file can have very many.
let private unitsWith (cancellation: CancellationToken) (text: string) (symbols: string list) =

    let options =
        CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Regular, symbols)

    let tree =
        CSharpSyntaxTree.ParseText(text, options, cancellationToken = cancellation)

    if tree.GetDiagnostics cancellation |> Seq.exists (fun d -> d.Id = tooComplex) then
        raise (InsufficientExecutionStackException())

    let root = tree.GetCompilationUnitRoot cancellation

    let top =
        match root.Members |> Seq.filter (fun m -> m :? GlobalStatementSyntax) |> List.ofSeq with
        | [] -> []
        | statements ->
            [
                {
                    Label = topLevel
                    At = statements.Head.GetFirstToken()
                    Nodes = statements |> List.map (fun s -> s :> SyntaxNode)
                    Chosen = 0
                    IsOwnCall = notItself
                }
            ]

    let units =
        root.DescendantNodes hasUnitsInside
        |> Seq.collect unitsAt
        |> Seq.append top
        |> Seq.map (toUnit cancellation)

    root, units

/// Most symbols of `#if` in a file. The time to read it grows with them.
let private maxSymbols = 25

/// Most units of a file that are kept.
let private maxUnits = 2_000

/// The symbols in conditions, in files that have any.
let private symbolsIn (root: SyntaxNode) : string list =
    if not root.ContainsDirectives then
        []
    else
        root.DescendantTrivia()
        |> Seq.choose (fun trivia ->
            match trivia.GetStructure() with
            | :? ConditionalDirectiveTriviaSyntax as d -> Some d.Condition
            | _ -> None)
        |> Seq.collect (fun condition -> condition.DescendantNodesAndSelf())
        |> Seq.choose (fun node ->
            match node with
            | :? IdentifierNameSyntax as name -> Some name.Identifier.ValueText
            | _ -> None)
        |> Seq.distinct
        |> List.ofSeq

/// The largest values that a unit has in two versions of the file.
let private worst (a: Unit) (b: Unit) : Unit =
    { (if b.Complexity > a.Complexity then b else a) with
        Nesting = max a.Nesting b.Nesting
        Parameters = max a.Parameters b.Parameters
        Length = max a.Length b.Length
    }

/// The symbols to define for each version of a file: all, each alone, and all but one.
let private versionsOf (symbols: string list) : string list list =
    [
        symbols
        for symbol in symbols do
            [ symbol ]
            symbols |> List.filter ((<>) symbol)
    ]
    |> List.filter (List.isEmpty >> not)
    |> List.distinct

/// Why a file is not measured.
exception private TooMuch of reason: string

/// The units in all versions of a file, and whether a tool wrote it. A version can show more symbols, for example when
/// they were in a comment before, and then there are more versions.
let private explore (cancellation: CancellationToken) (keep: Unit -> bool) (text: string) : Measured =
    let known = SortedSet<string>(StringComparer.Ordinal)
    let tried = HashSet<string>()
    let found = Dictionary<struct (int * int * string), Unit>()
    let mutable first = None

    let add (unit: Unit) =
        // The place is the same in each version, but the first statement of a program can depend on a symbol.
        let key =
            if unit.Name = topLevel then
                struct (0, 0, topLevel)
            else
                struct (unit.Line, unit.Column, unit.Name)

        match found.TryGetValue key with
        | true, other -> found[key] <- worst other unit
        | false, _ -> found[key] <- unit

        if found.Count > maxUnits then
            raise (TooMuch $"more than {maxUnits} of its functions are above a limit")

    let read (symbols: string list) =
        let root, units = unitsWith cancellation text symbols
        units |> Seq.filter keep |> Seq.iter add
        first <- first |> Option.orElse (Some root)
        known.UnionWith(symbolsIn root)

        if known.Count > maxSymbols then
            raise (TooMuch $"its #if have more than {maxSymbols} symbols")

    let mutable waiting = [ [] ]

    while not waiting.IsEmpty do
        for symbols in waiting do
            if tried.Add(String.Join(' ', symbols)) then
                read symbols

        waiting <-
            versionsOf (List.ofSeq known)
            |> List.filter (fun symbols -> not (tried.Contains(String.Join(' ', symbols))))

    {
        IsGenerated = first |> Option.exists isGenerated
        Units = found.Values |> Seq.sortBy (fun u -> u.Line, u.Column) |> List.ofSeq
    }

let private measureHere
    (cancellation: CancellationToken)
    (keep: Unit -> bool)
    (text: string)
    : Result<Measured, string> =
    try
        Ok(explore cancellation keep text)
    with
    | TooMuch reason -> Error reason
    | :? InsufficientExecutionStackException -> Error "the code is nested too deeply to measure"
    | :? OperationCanceledException -> Error "it takes too long"
    // On a thread of its own, anything that is not caught ends the program.
    | ex -> Error $"{ex.GetType().Name}: {ex.Message}"

/// The units of a file that are to be kept, or why it cannot be measured. A unit is judged in each version of the file
/// that `#if` makes, so `keep` should ask for a value above a limit. Not seen is a branch that needs several symbols and
/// the absence of several others. On a thread with a stack that does not depend on the caller.
let measure (cancellation: CancellationToken) (keep: Unit -> bool) (text: string) : Result<Measured, string> =
    let mutable result = Error "it was not measured"

    let thread =
        Thread((fun () -> result <- measureHere cancellation keep text), 16 * 1024 * 1024)

    thread.Start()
    thread.Join()
    result
