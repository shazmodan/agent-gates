/// Pure C# scanner: source text to occurrences. Syntax only: no compilation, no semantic model.
/// Input may be hostile, so the tree is walked once with an explicit stack and no step per
/// occurrence depends on how deep the tree is.
module AgentGates.ChangeGuard.CSharpScan

open System
open System.Collections.Generic
open System.Text
open System.Threading
open Microsoft.CodeAnalysis
open Microsoft.CodeAnalysis.CSharp
open Microsoft.CodeAnalysis.CSharp.Syntax
open Microsoft.CodeAnalysis.Text
open AgentGates.Core
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.Scanning

/// A piece of an occurrence's snippet.
type private Part =
    | Literal of string
    /// The tokens inside a node's or token's full span.
    | Source of TextSpan

/// An occurrence before its snippet and location are computed.
type private Found =
    {
        RuleId: string
        Anchor: TextSpan
        Parts: Part list
        Symbol: string
        Title: string
    }

// ---- Names ----

/// The name a declaration adds to the enclosing symbol.
let private declaredName (node: SyntaxNode) : string option =
    match node with
    | :? BaseNamespaceDeclarationSyntax as n -> Some(n.Name.ToString())
    | :? BaseTypeDeclarationSyntax as t -> Some t.Identifier.ValueText
    | :? DelegateDeclarationSyntax as d -> Some d.Identifier.ValueText
    | :? MethodDeclarationSyntax as m -> Some m.Identifier.ValueText
    | :? ConstructorDeclarationSyntax -> Some ".ctor"
    | :? DestructorDeclarationSyntax -> Some "Finalize"
    | :? PropertyDeclarationSyntax as p -> Some p.Identifier.ValueText
    | :? EventDeclarationSyntax as e -> Some e.Identifier.ValueText
    | :? IndexerDeclarationSyntax -> Some "this[]"
    | :? OperatorDeclarationSyntax as o -> Some("operator " + o.OperatorToken.ValueText)
    | :? ConversionOperatorDeclarationSyntax -> Some "operator"
    | :? LocalFunctionStatementSyntax as l -> Some l.Identifier.ValueText
    | :? VariableDeclaratorSyntax as v when (v.Parent.Parent :? BaseFieldDeclarationSyntax) ->
        Some v.Identifier.ValueText
    | _ -> None

let private lastName (name: NameSyntax) : string =
    match name with
    | :? QualifiedNameSyntax as q -> q.Right.Identifier.ValueText
    | :? AliasQualifiedNameSyntax as a -> a.Name.Identifier.ValueText
    | :? SimpleNameSyntax as s -> s.Identifier.ValueText
    | _ -> ""

/// For `x.Name` and `?.Name`, the member name.
let private memberName (expression: ExpressionSyntax) : SimpleNameSyntax option =
    match expression with
    | :? MemberAccessExpressionSyntax as m -> Some m.Name
    | :? MemberBindingExpressionSyntax as m -> Some m.Name
    | _ -> None

let rec private withoutParentheses (expression: ExpressionSyntax) =
    match expression with
    | :? ParenthesizedExpressionSyntax as p -> withoutParentheses p.Expression
    | e -> e

/// Steps taken along a call chain to find the receiver before `?.`. Bounded because chains in
/// hostile input can be as deep as the file is long.
let private maxChainSteps = 8

/// The node whose text identifies a member access: for `a?.B` the part after '?' alone would not
/// name the receiver, so the nearest conditional access is used.
let private withReceiver (node: ExpressionSyntax) : SyntaxNode =
    let rec startsWithBinding (e: ExpressionSyntax) steps =
        match e with
        | :? MemberBindingExpressionSyntax
        | :? ElementBindingExpressionSyntax -> true
        | _ when steps = 0 -> false
        | :? MemberAccessExpressionSyntax as m -> startsWithBinding m.Expression (steps - 1)
        | :? InvocationExpressionSyntax as i -> startsWithBinding i.Expression (steps - 1)
        | :? ElementAccessExpressionSyntax as a -> startsWithBinding a.Expression (steps - 1)
        | _ -> false

    let rec climb (n: SyntaxNode) steps =
        match n with
        | null -> node :> SyntaxNode
        | :? ConditionalAccessExpressionSyntax -> n
        | _ when steps = 0 -> node
        | _ -> climb n.Parent (steps - 1)

    if startsWithBinding node maxChainSteps then
        climb node.Parent maxChainSteps
    else
        node

// ---- Rules on nodes ----

let private isEventHandler (parameters: ParameterListSyntax) =
    let typeName (p: ParameterSyntax) =
        match p.Type with
        | :? NullableTypeSyntax as n -> n.ElementType
        | t -> t

    let isObject (t: TypeSyntax) =
        match t with
        | :? PredefinedTypeSyntax as p -> p.Keyword.IsKind SyntaxKind.ObjectKeyword
        | :? NameSyntax as n -> lastName n = "Object"
        | _ -> false

    let isEventArgs (t: TypeSyntax) =
        match t with
        | :? NameSyntax as n -> (lastName n).EndsWith("EventArgs", StringComparison.Ordinal)
        | _ -> false

    parameters.Parameters.Count = 2
    && isObject (typeName parameters.Parameters[0])
    && isEventArgs (typeName parameters.Parameters[1])

let private asyncVoid
    (modifiers: SyntaxTokenList)
    (returnType: TypeSyntax)
    (name: SyntaxToken)
    (parameters: ParameterListSyntax)
    =
    let isVoid =
        match returnType with
        | :? PredefinedTypeSyntax as p -> p.Keyword.IsKind SyntaxKind.VoidKeyword
        | _ -> false

    match modifiers |> Seq.tryFind (fun m -> m.IsKind SyntaxKind.AsyncKeyword) with
    | Some keyword when isVoid && not (isEventHandler parameters) ->
        [
            "CG013",
            TextSpan.FromBounds(keyword.SpanStart, parameters.Span.End),
            [ Literal("async void " + name.ValueText) ],
            "async void: exceptions cannot be caught by the caller; return Task instead"
        ]
    | _ -> []

/// The declaration or cast a type belongs to, so that `dynamic a` and `dynamic b` differ.
let private typeContext (typeNode: SyntaxNode) : Part list =
    let rec outermost (n: SyntaxNode) =
        match n.Parent with
        | :? TypeSyntax
        | :? TypeArgumentListSyntax
        | :? TupleElementSyntax
        | :? ArrayRankSpecifierSyntax -> outermost n.Parent
        | _ -> n

    let outer = outermost typeNode

    let named (name: SyntaxToken) =
        [ Source outer.FullSpan; Source name.FullSpan ]

    match outer.Parent with
    | :? VariableDeclarationSyntax as v when v.Variables.Count > 0 -> named v.Variables[0].Identifier
    | :? ParameterSyntax as p -> named p.Identifier
    | :? MethodDeclarationSyntax as m -> named m.Identifier
    | :? LocalFunctionStatementSyntax as l -> named l.Identifier
    | :? PropertyDeclarationSyntax as p -> named p.Identifier
    | :? CastExpressionSyntax as c -> [ Source c.FullSpan ]
    | _ -> [ Source outer.FullSpan ]

let private attributeRule (a: AttributeSyntax) =
    match lastName a.Name with
    | "SuppressMessage"
    | "SuppressMessageAttribute" ->
        let isJustification (arg: AttributeArgumentSyntax) =
            not (isNull arg.NameEquals)
            && arg.NameEquals.Name.Identifier.ValueText = "Justification"

        let arguments =
            if isNull a.ArgumentList then
                []
            else
                a.ArgumentList.Arguments
                |> Seq.filter (isJustification >> not)
                |> Seq.collect (fun arg -> [ Literal ","; Source arg.FullSpan ])
                |> List.ofSeq

        [ "CG002", a.Span, Literal "SuppressMessage" :: arguments, "new suppression" ]
    | _ -> []

let private resultRule (node: ExpressionSyntax) (name: SimpleNameSyntax) =
    let isUse =
        match node.Parent with
        | :? InvocationExpressionSyntax as i -> not (obj.ReferenceEquals(i.Expression, node))
        // Task<T>.Result is read-only, so an assignment is to some other Result.
        | :? AssignmentExpressionSyntax as a -> not (obj.ReferenceEquals(a.Left, node))
        | _ -> true

    if isUse && name :? IdentifierNameSyntax && name.Identifier.ValueText = "Result" then
        [
            "CG012", name.Span, [ Source (withReceiver node).FullSpan ], "sync-over-async: await instead of .Result"
        ]
    else
        []

let private invocationRule (i: InvocationExpressionSyntax) =
    let finding (name: SimpleNameSyntax) what =
        [
            "CG012", name.Span, [ Source (withReceiver i).FullSpan ], "sync-over-async: await instead of " + what
        ]

    match memberName i.Expression with
    | Some name when name.Identifier.ValueText = "Wait" -> finding name ".Wait()"
    | Some name when name.Identifier.ValueText = "GetResult" ->
        match i.Expression with
        | :? MemberAccessExpressionSyntax as m ->
            match withoutParentheses m.Expression with
            | :? InvocationExpressionSyntax as receiver when
                memberName receiver.Expression
                |> Option.exists (fun n -> n.Identifier.ValueText = "GetAwaiter")
                ->
                finding name ".GetAwaiter().GetResult()"
            | _ -> []
        | _ -> []
    | _ -> []

/// The occurrences at one node: rule, anchor, snippet parts and message title.
let private nodeRules (node: SyntaxNode) : (string * TextSpan * Part list * string) list =
    match node with
    | :? PostfixUnaryExpressionSyntax as p when p.IsKind SyntaxKind.SuppressNullableWarningExpression ->
        [
            "CG010", p.OperatorToken.Span, [ Source p.FullSpan ], "null-forgiving operator"
        ]
    | :? IdentifierNameSyntax as n when n.Identifier.Text = "dynamic" && SyntaxFacts.IsInTypeOnlyContext n ->
        [ "CG011", n.Span, typeContext n, "dynamic type" ]
    | :? MemberAccessExpressionSyntax as m -> resultRule m m.Name
    | :? MemberBindingExpressionSyntax as m -> resultRule m m.Name
    | :? InvocationExpressionSyntax as i -> invocationRule i
    | :? MethodDeclarationSyntax as m -> asyncVoid m.Modifiers m.ReturnType m.Identifier m.ParameterList
    | :? LocalFunctionStatementSyntax as l -> asyncVoid l.Modifiers l.ReturnType l.Identifier l.ParameterList
    | :? CatchClauseSyntax as c when c.Block.Statements |> Seq.forall (fun s -> s :? EmptyStatementSyntax) ->
        [ "CG014", c.Span, [ Source c.FullSpan ], "empty catch block" ]
    | :? AttributeSyntax as a -> attributeRule a
    | _ -> []

// ---- Rules on directives ----

/// `8602` and `CS8602` are the same warning.
let private normalizeCode (code: string) =
    let digits =
        if code.StartsWith("CS", StringComparison.OrdinalIgnoreCase) then
            code.Substring 2
        else
            code

    match Int32.TryParse(digits, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with
    | true, n -> "CS" + n.ToString("D4", Globalization.CultureInfo.InvariantCulture)
    | _ -> code

let private directiveRules (directive: SyntaxNode) : (string * TextSpan * Part list * string) list =
    match directive with
    | :? PragmaWarningDirectiveTriviaSyntax as p when p.DisableOrRestoreKeyword.IsKind SyntaxKind.DisableKeyword ->
        let found code =
            "CG001", p.Span, [ Literal("#pragma warning disable " + code) ], "new suppression"

        if p.ErrorCodes.Count = 0 then
            [ found "(all)" ]
        else
            // One occurrence per code, so that editing a list reports only the codes that were added.
            [ for code in p.ErrorCodes -> found (normalizeCode (code.ToString())) ]
    | :? NullableDirectiveTriviaSyntax as n when n.SettingToken.IsKind SyntaxKind.DisableKeyword ->
        [
            "CG015", n.Span, [ Literal(Text.normalizeWhitespace (n.ToString())) ], "nullable analysis turned off"
        ]
    | _ -> []

/// The directives attached to a token, including those inside code the parser skipped.
let rec private directives (token: SyntaxToken) : SyntaxNode seq =
    if not token.HasStructuredTrivia then
        Seq.empty
    else
        Seq.append token.LeadingTrivia token.TrailingTrivia
        |> Seq.filter (fun t -> t.HasStructure)
        |> Seq.collect (fun t ->
            match t.GetStructure() with
            | :? SkippedTokensTriviaSyntax as s -> s.Tokens |> Seq.collect directives
            | structure -> Seq.singleton structure)

// ---- Walking ----

/// What one walk over the tree finds, all in source order.
type private Contents =
    {
        Found: List<Found>
        Tokens: List<SyntaxToken>
        /// `#if`, `#elif`, `#else`, `#endif`, `#define` and `#undef`, also in inactive code, but not
        /// misplaced ones, which the compiler rejects.
        Conditionals: List<DirectiveTriviaSyntax>
    }

/// Walks the tree once.
let private walk (cancellation: CancellationToken) (root: SyntaxNode) : Contents =
    let found = List<Found>()
    let tokens = List<SyntaxToken>()
    let conditionals = List<DirectiveTriviaSyntax>()
    let pending = Stack<struct (SyntaxNodeOrToken * string)>()

    let report symbol results =
        for (ruleId, anchor, parts, title) in results do
            found.Add
                {
                    RuleId = ruleId
                    Anchor = anchor
                    Parts = parts
                    Symbol = symbol
                    Title = title
                }

    pending.Push(struct (SyntaxNodeOrToken.op_Implicit root, ""))

    while pending.Count > 0 do
        cancellation.ThrowIfCancellationRequested()
        let struct (item, scope) = pending.Pop()

        if item.IsToken then
            let token = item.AsToken()

            for d in directives token do
                report scope (directiveRules d)

                match d with
                | :? ConditionalDirectiveTriviaSyntax
                | :? ElseDirectiveTriviaSyntax
                | :? EndIfDirectiveTriviaSyntax
                | :? DefineDirectiveTriviaSyntax
                | :? UndefDirectiveTriviaSyntax -> conditionals.Add(d :?> DirectiveTriviaSyntax)
                | _ -> ()

            if token.Span.Length > 0 then
                tokens.Add token
        else
            let node = item.AsNode()

            let scope =
                match declaredName node with
                | None -> scope
                | Some name -> nestedSymbol scope name

            report scope (nodeRules node)

            for child in node.ChildNodesAndTokens().Reverse() do
                pending.Push(struct (child, scope))

    {
        Found = found
        Tokens = tokens
        Conditionals = conditionals
    }

// ---- Nesting limits ----

/// Deepest bracket nesting parsed. Roslyn guards most of its recursion against stack overflow, but
/// not its lookahead for tuple and generic types, so nesting must be bounded before parsing. The
/// C# compiler itself gives up at about this depth.
let private maxNesting = 2_000

/// Most opening brackets inside one interpolated string. Its text may be a large HTML or JSON
/// template, so this cannot be as low as `maxNesting`.
let private maxInterpolatedBrackets = 10_000

/// Most interpolated strings in a file. Roslyn's lexer recurses for interpolated strings inside
/// interpolated strings, and takes quadratic time when they are unterminated.
let private maxInterpolations = 10_000

/// Most interpolated strings inside one interpolated string. Roslyn reads the text again for every
/// level, so deep nesting takes quadratic time.
let private maxNestedInterpolations = 200

let private count (character: char) (text: string) = text.AsSpan().Count character

/// How many `$"` and `$@"` a text contains.
let private interpolationStarts (text: string) =
    text.AsSpan().Count("$\"".AsSpan()) + text.AsSpan().Count("$@\"".AsSpan())

/// Whether brackets nest deeper than `maxNesting`. Works on Roslyn's tokens, so brackets in
/// comments and strings cannot distort the count. The holes of an interpolated string are inside
/// one token, so there every opening bracket counts as a level.
let private nestsTooDeeply (cancellation: CancellationToken) (text: string) (options: CSharpParseOptions) : bool =
    interpolationStarts text > maxInterpolations
    || (let mutable parens = 0
        let mutable brackets = 0
        let mutable braces = 0
        let mutable angles = 0

        let close depth = max 0 (depth - 1)

        SyntaxFactory.ParseTokens(text, options = options)
        |> Seq.exists (fun token ->
            cancellation.ThrowIfCancellationRequested()

            match token.Kind() with
            | SyntaxKind.OpenParenToken -> parens <- parens + 1
            | SyntaxKind.CloseParenToken -> parens <- close parens
            | SyntaxKind.OpenBracketToken -> brackets <- brackets + 1
            | SyntaxKind.CloseBracketToken -> brackets <- close brackets
            | SyntaxKind.LessThanToken -> angles <- angles + 1
            | SyntaxKind.GreaterThanToken -> angles <- close angles
            // Type arguments never span these, so earlier '<' were comparisons.
            | SyntaxKind.SemicolonToken -> angles <- 0
            | SyntaxKind.OpenBraceToken ->
                angles <- 0
                braces <- braces + 1
            | SyntaxKind.CloseBraceToken ->
                angles <- 0
                braces <- close braces
            | _ -> ()

            let isInterpolated = token.Text.StartsWith '$' || token.Text.StartsWith "@$"

            let insideToken =
                if isInterpolated then
                    Seq.sumBy (fun c -> count c token.Text) [ '('; '['; '{'; '<' ]
                else
                    0

            parens + brackets + braces + angles > maxNesting
            || insideToken > maxInterpolatedBrackets
            || (isInterpolated && interpolationStarts token.Text > maxNestedInterpolations)))

/// Scans one parse of the text. The directives are None when the parser gave up on part of it.
let private scanParsed
    (cancellation: CancellationToken)
    (path: string)
    (text: string)
    (options: CSharpParseOptions)
    : Occurrence list * DirectiveTriviaSyntax list option =
    let tree = CSharpSyntaxTree.ParseText(text, options)
    let root = tree.GetRoot()
    let contents = walk cancellation root
    let tokens = contents.Tokens
    let starts = lineStarts text
    let intern = interner ()

    /// Token texts inside the parts, separated by spaces (so without trivia).
    let snippet (parts: Part list) =
        let sb = StringBuilder()

        let add (s: string) =
            if sb.Length > 0 then
                sb.Append ' ' |> ignore

            sb.Append(prefix maxSnippet s) |> ignore

        for part in parts do
            match part with
            | Literal s -> add s
            | Source span ->
                let mutable i = firstIndex tokens.Count (fun i -> tokens[i].SpanStart < span.Start)

                while i < tokens.Count && tokens[i].Span.End <= span.End && sb.Length < maxSnippet do
                    add tokens[i].Text
                    i <- i + 1

        truncate maxSnippet (sb.ToString())

    /// The source text of the parts as written, shortened.
    let excerpt (parts: Part list) =
        let piece part =
            match part with
            | Literal s -> s
            | Source span ->
                let first = firstIndex tokens.Count (fun i -> tokens[i].SpanStart < span.Start)

                if first < tokens.Count && tokens[first].SpanStart < span.End then
                    let start = tokens[first].SpanStart

                    text.Substring(start, min (span.End - start) (4 * maxExcerpt + 1))
                    |> prefix (4 * maxExcerpt)
                else
                    ""

        parts
        |> List.truncate 8
        |> List.map piece
        |> String.concat " "
        |> Text.normalizeWhitespace
        |> truncate maxExcerpt

    let occurrences =
        [
            for f in contents.Found do
                cancellation.ThrowIfCancellationRequested()

                {
                    RuleId = f.RuleId
                    Location = locate path starts f.Anchor.Start f.Anchor.End
                    Snippet = intern (snippet f.Parts)
                    EnclosingSymbol = f.Symbol
                    CountOnly = false
                    Message = intern (f.Title + ": " + excerpt f.Parts)
                }
        ]

    // CS8078: the parser's recursion limit; the rest of the file is one skipped token.
    let gaveUp =
        root.ContainsDiagnostics
        && tree.GetDiagnostics() |> Seq.exists (fun d -> d.Id = "CS8078")

    occurrences,
    (if gaveUp then
         None
     else
         Some(List.ofSeq contents.Conditionals))

// ---- Conditional compilation ----

/// Most of the characters `(`, `!`, `=`, `&` and `|` in one condition. Roslyn recurses for operators
/// and parentheses without a guard, so a long condition would end the process with a stack overflow.
let private maxConditionOperators = 2_000

/// Most times that `#if` and `#elif` are written in a file. Roslyn recurses for each `#if` nested in
/// inactive code, and takes quadratic time for many `#elif`. The depth itself cannot be read from the
/// text: whether an `#endif` counts depends on `#region`.
let private maxWrittenConditions = 10_000

/// Whether conditional directives could overflow Roslyn's stack. Works on the text, because it must
/// be known before Roslyn reads it, so lines in strings and comments count too.
let private hasDangerousDirectives (text: string) : bool =
    let mutable conditions = 0
    let mutable inCondition = false
    let mutable operators = 0
    let mutable isDangerous = false

    /// Whether Roslyn could read this keyword after the '#' at an offset. It allows white space
    /// before the keyword, and neither escapes nor invisible characters in it. What follows decides
    /// too: `#iframe` is no directive. Letters outside ASCII are not excluded, which is the safe side.
    let isDirective hash (keyword: string) =
        let mutable start = hash + 1

        while start < text.Length && SyntaxFacts.IsWhitespace text[start] do
            start <- start + 1

        let next = start + keyword.Length

        String.CompareOrdinal(text, start, keyword, 0, keyword.Length) = 0
        && (next >= text.Length
            || not (Char.IsAsciiLetterOrDigit text[next] || text[next] = '_'))

    let mutable i = 0

    while not isDangerous && i < text.Length do
        match text[i] with
        | c when SyntaxFacts.IsNewLine c ->
            inCondition <- false
            operators <- 0
        // Not only at the start of a line: Roslyn also reads the condition of a misplaced directive.
        | '#' when isDirective i "if" || isDirective i "elif" ->
            inCondition <- true
            conditions <- conditions + 1
        | '('
        | '!'
        | '='
        | '&'
        | '|' when inCondition -> operators <- operators + 1
        | _ -> ()

        isDangerous <- operators > maxConditionOperators || conditions > maxWrittenConditions
        i <- i + 1

    isDangerous

let rec private toCondition (expression: ExpressionSyntax) : Conditional.Condition =
    match expression with
    | :? ParenthesizedExpressionSyntax as p -> toCondition p.Expression
    | :? PrefixUnaryExpressionSyntax as n -> Conditional.Not(toCondition n.Operand)
    | :? BinaryExpressionSyntax as b ->
        let operands = toCondition b.Left, toCondition b.Right

        match b.Kind() with
        | SyntaxKind.LogicalAndExpression -> Conditional.And operands
        | SyntaxKind.LogicalOrExpression -> Conditional.Or operands
        | SyntaxKind.EqualsExpression -> Conditional.Equal operands
        | _ -> Conditional.Not(Conditional.Equal operands)
    | :? IdentifierNameSyntax as name ->
        match name.Identifier.ValueText with
        // Roslyn reads `True` or an escaped `true` as the literal, whatever is defined.
        | text when Ascii.EqualsIgnoreCase(text, "true") -> Conditional.Constant true
        | text when Ascii.EqualsIgnoreCase(text, "false") -> Conditional.Constant false
        // A missing operand. The compiler rejects the file, also when the directive is inactive.
        | "" -> Conditional.Constant false
        | text -> Conditional.Symbol text
    | e -> Conditional.Constant(e.IsKind SyntaxKind.TrueLiteralExpression)

let private toDirective (directive: DirectiveTriviaSyntax) : Conditional.Directive =
    match directive with
    | :? IfDirectiveTriviaSyntax as d -> Conditional.If(toCondition d.Condition)
    | :? ElifDirectiveTriviaSyntax as d -> Conditional.Elif(toCondition d.Condition)
    | :? ElseDirectiveTriviaSyntax -> Conditional.Else
    | :? DefineDirectiveTriviaSyntax as d -> Conditional.Define d.Name.ValueText
    | :? UndefDirectiveTriviaSyntax as d -> Conditional.Undefine d.Name.ValueText
    | _ -> Conditional.EndIf

/// A directive with its offset, and for a branch whether Roslyn compiled it.
let private toSeen (directive: DirectiveTriviaSyntax) : Conditional.Seen =
    {
        Position = directive.HashToken.SpanStart
        Directive = toDirective directive
        IsTaken =
            match directive with
            | :? BranchingDirectiveTriviaSyntax as d -> Some d.BranchTaken
            | _ -> None
    }

/// Scans a file on the current thread, which needs a large stack. `report` gets the occurrences.
let internal scanText
    (path: string)
    (text: string)
    (cancellation: CancellationToken)
    (report: Occurrence list -> unit)
    : FileScan =
    let tooDeep =
        Error(skipped "code is nested too deeply to parse; not scanned completely")

    let parse (symbols: Set<string>) =
        let options =
            CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Regular, symbols)

        if nestsTooDeeply cancellation text options then
            tooDeep
        else
            match scanParsed cancellation path text options with
            | occurrences, Some directives -> Ok(occurrences, List.map toSeen directives)
            | occurrences, None ->
                report occurrences
                tooDeep

    if hasDangerousDirectives text then
        skipped "#if conditions are too long or too many to parse; not scanned completely"
    else
        Conditional.scanAll cancellation report Set.empty parse

/// Scans a C# source text for CG001, CG002 and CG010–CG015. Text with `#if` is scanned once for every
/// combination of branches that the compiler can see.
let scan: Scanner = fun path text -> scanWithin parseTimeout (scanText path text)
