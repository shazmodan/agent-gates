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

/// A function, or something else with code of its own, with what was measured. Lambdas and local functions belong to
/// the one that they are in.
type Unit =
    {
        /// With the names of its types.
        Name: string
        Line: int
        Column: int
        Complexity: int
        /// What the complexity comes from, in the order of the code: a word for it, how much, and the line.
        Parts: (string * int * int) list
        /// How many statements that branch or repeat are in each other.
        Nesting: int
        /// None for a signature that is given by something else, such as that of an override.
        Parameters: int
        /// The lines with code.
        Length: int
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
type private Counter(isOwnCall: InvocationExpressionSyntax -> bool) =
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

    /// A calculation. A long one is deep on the left.
    member private this.VisitOperator(depth: Depth, node: SyntaxNode) =
        let mutable rest = Some node

        while rest.IsSome do
            match operatorOf rest.Value with
            | Some(left, token, right) when not (isLogical token) ->
                this.Visit(depth, right)
                rest <- Some left
            | _ ->
                this.Visit(depth, rest.Value)
                rest <- None

    member this.Visit(depth: Depth, node: SyntaxNode) : unit =
        RuntimeHelpers.EnsureSufficientExecutionStack()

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

let private typeNames (node: SyntaxNode) : string list =
    node.Ancestors()
    |> Seq.choose (fun parent ->
        match parent with
        | :? BaseTypeDeclarationSyntax as t -> Some t.Identifier.Text
        | _ -> None)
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
    | :? PropertyDeclarationSyntax as p -> p.Identifier.Text
    | :? EventDeclarationSyntax as e -> e.Identifier.Text
    | _ -> "this[]"

let private methodName (node: BaseMethodDeclarationSyntax) : string * SyntaxToken * ExplicitInterfaceSpecifierSyntax =
    match node with
    | :? MethodDeclarationSyntax as m -> m.Identifier.Text, m.Identifier, m.ExplicitInterfaceSpecifier
    | :? ConstructorDeclarationSyntax as c -> c.Identifier.Text, c.Identifier, null
    | :? DestructorDeclarationSyntax as d -> $"~{d.Identifier.Text}", d.TildeToken, null
    | :? OperatorDeclarationSyntax as o ->
        $"operator {o.OperatorToken.Text}", o.OperatorKeyword, o.ExplicitInterfaceSpecifier
    | :? ConversionOperatorDeclarationSyntax as o ->
        $"{o.ImplicitOrExplicitKeyword.Text} operator {o.Type}", o.OperatorKeyword, o.ExplicitInterfaceSpecifier
    | _ -> node.Kind().ToString(), node.GetFirstToken(), null

/// The units that a node is, without those in it.
let private unitsAt (node: SyntaxNode) : Found list =
    let one label at chosen =
        [
            {
                Label = label
                At = at
                Nodes = [ node ]
                Chosen = chosen
                IsOwnCall = notItself
            }
        ]

    match node with
    | :? BaseMethodDeclarationSyntax as m ->
        let name, at, explicitInterface = methodName m
        let chosen = chosenParameters m.Modifiers explicitInterface m.ParameterList

        match m with
        | :? MethodDeclarationSyntax as method ->
            one name at chosen
            |> List.map (fun u ->
                { u with
                    IsOwnCall = callsMethod method
                })
        | _ -> one name at chosen
    | :? AccessorDeclarationSyntax as a when not (isNull a.Body && isNull a.ExpressionBody) ->
        one $"{propertyName a.Parent.Parent}.{a.Keyword.Text}" a.Keyword 0
    | :? PropertyDeclarationSyntax as p when not (isNull p.ExpressionBody && isNull p.Initializer) ->
        one p.Identifier.Text p.Identifier 0
    | :? IndexerDeclarationSyntax as i when not (isNull i.ExpressionBody) ->
        one "this[]" i.ThisKeyword (chosenParameters i.Modifiers i.ExplicitInterfaceSpecifier i.ParameterList)
    | :? VariableDeclaratorSyntax as v when not (isNull v.Initializer) -> one v.Identifier.Text v.Identifier 0
    | :? ClassDeclarationSyntax as c when not (isNull c.ParameterList) ->
        [
            {
                Label = $"{c.Identifier.Text}.{c.Identifier.Text}"
                At = c.Identifier
                Nodes = [ c.ParameterList ]
                Chosen = c.ParameterList.Parameters.Count
                IsOwnCall = notItself
            }
        ]
    | :? StructDeclarationSyntax as s when not (isNull s.ParameterList) ->
        [
            {
                Label = $"{s.Identifier.Text}.{s.Identifier.Text}"
                At = s.Identifier
                Nodes = [ s.ParameterList ]
                Chosen = s.ParameterList.Parameters.Count
                IsOwnCall = notItself
            }
        ]
    | _ -> []

/// Whether there can be units in a node. Not in the code of another one.
let private hasUnitsInside (node: SyntaxNode) =
    match node with
    | :? CompilationUnitSyntax
    | :? BaseNamespaceDeclarationSyntax
    | :? BaseTypeDeclarationSyntax
    | :? BasePropertyDeclarationSyntax
    | :? AccessorListSyntax
    | :? FieldDeclarationSyntax
    | :? VariableDeclarationSyntax -> true
    | _ -> false

let private toUnit (found: Found) : Unit =
    let counter = Counter found.IsOwnCall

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
        Length = linesOfCode found.Nodes
    }

/// The compiler gives up on code that is nested too deeply, and leaves the rest out.
let private tooComplex = "CS8078"

let private measureHere (text: string) : Result<Unit list, string> =
    let tooDeep = Error "the code is nested too deeply to measure"

    try
        let options =
            CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Regular)

        let tree = CSharpSyntaxTree.ParseText(text, options)

        if tree.GetDiagnostics() |> Seq.exists (fun d -> d.Id = tooComplex) then
            tooDeep
        else
            let root = tree.GetCompilationUnitRoot()

            let top =
                match root.Members |> Seq.filter (fun m -> m :? GlobalStatementSyntax) |> List.ofSeq with
                | [] -> []
                | statements ->
                    [
                        {
                            Label = "<top-level>"
                            At = statements.Head.GetFirstToken()
                            Nodes = statements |> List.map (fun s -> s :> SyntaxNode)
                            Chosen = 0
                            IsOwnCall = notItself
                        }
                    ]

            let others =
                root.DescendantNodes hasUnitsInside |> Seq.collect unitsAt |> List.ofSeq

            Ok(top @ others |> List.map toUnit)
    with :? InsufficientExecutionStackException ->
        tooDeep

/// The units of a file, or why it cannot be measured. Code in a branch of `#if` that needs a symbol is not seen. On a
/// thread with a stack that does not depend on the caller.
let measure (text: string) : Result<Unit list, string> =
    let mutable result = Error "it was not measured"
    let thread = Thread((fun () -> result <- measureHere text), 16 * 1024 * 1024)
    thread.Start()
    thread.Join()
    result
