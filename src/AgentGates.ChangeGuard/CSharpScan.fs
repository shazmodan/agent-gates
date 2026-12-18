/// Pure C# scanner: source text to occurrences. Syntax only: no compilation, no semantic model.
/// Input may be hostile, so the tree is walked once with an explicit stack and no step per
/// occurrence depends on how deep the tree is.
module AgentGates.ChangeGuard.CSharpScan

open System
open System.Collections.Generic
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open Microsoft.CodeAnalysis
open Microsoft.CodeAnalysis.CSharp
open Microsoft.CodeAnalysis.CSharp.Syntax
open Microsoft.CodeAnalysis.Text
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.ChangeGuard.Model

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

/// Longest snippet kept, in characters; bounds memory for hostile input.
let private maxSnippet = 1000

/// Longest source excerpt in a message.
let private maxExcerpt = 80

/// The start of a text, at most `limit` characters, without splitting a surrogate pair.
let private prefix (limit: int) (text: string) =
    if text.Length <= limit then
        text
    elif Char.IsHighSurrogate text[limit - 1] then
        text.Substring(0, limit - 1)
    else
        text.Substring(0, limit)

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
            "CG012", name.Span, [ Source (withReceiver i).FullSpan ], $"sync-over-async: await instead of {what}"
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

/// Longest enclosing symbol kept as it is. Without a bound, nested types with long names would
/// take memory proportional to the depth times the file size.
let private maxSymbol = 1000

/// Replaces the end of an overlong symbol with a hash of the whole, so symbols stay distinct.
let private boundSymbol (symbol: string) =
    if symbol.Length <= maxSymbol then
        symbol
    else
        let hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes symbol))
        prefix (maxSymbol / 2) symbol + "…" + hash.Substring(0, 16)

/// Walks the tree once. Returns the raw occurrences and every token, both in source order.
let private walk (root: SyntaxNode) : List<Found> * List<SyntaxToken> =
    let found = List<Found>()
    let tokens = List<SyntaxToken>()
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
        let struct (item, scope) = pending.Pop()

        if item.IsToken then
            let token = item.AsToken()

            for d in directives token do
                report scope (directiveRules d)

            if token.Span.Length > 0 then
                tokens.Add token
        else
            let node = item.AsNode()

            let scope =
                match declaredName node with
                | None -> scope
                | Some name when scope = "" -> boundSymbol (Text.normalizeWhitespace name)
                | Some name -> boundSymbol (scope + "." + Text.normalizeWhitespace name)

            report scope (nodeRules node)

            for child in node.ChildNodesAndTokens().Reverse() do
                pending.Push(struct (child, scope))

    found, tokens

/// The first index in a sorted sequence for which `isBefore` is false.
let private firstIndex (count: int) (isBefore: int -> bool) =
    let mutable low = 0
    let mutable high = count

    while low < high do
        let mid = low + (high - low) / 2

        if isBefore mid then low <- mid + 1 else high <- mid

    low

/// Converts offsets to 1-based lines and columns, counting lines like git: only '\n' ends one.
/// (Roslyn also ends lines at U+2028, U+0085 and a lone '\r'.)
let private locator (path: string) (text: string) : TextSpan -> Location =
    let starts = List<int>([ 0 ])

    for i in 0 .. text.Length - 1 do
        if text[i] = '\n' then
            starts.Add(i + 1)

    let position offset =
        let line = firstIndex starts.Count (fun i -> starts[i] <= offset)
        line, offset - starts[line - 1] + 1

    fun span ->
        let startLine, startColumn = position span.Start
        let endLine, endColumn = position span.End

        {
            Path = path
            StartLine = startLine
            StartColumn = startColumn
            EndLine = endLine
            EndColumn = endColumn
        }

let private truncate (limit: int) (text: string) =
    if text.Length <= limit then
        text
    else
        prefix limit text + "…"

// ---- Nesting limits ----

/// Deepest bracket nesting parsed. Roslyn guards most of its recursion against stack overflow, but
/// not its lookahead for tuple and generic types, so nesting must be bounded before parsing. The
/// C# compiler itself gives up at about this depth.
let private maxNesting = 2_000

/// Most opening brackets inside one interpolated string. Its text may be a large HTML or JSON
/// template, so this cannot be as low as `maxNesting`.
let private maxInterpolatedBrackets = 10_000

/// Longest time for one parse of a file. Roslyn backtracks exponentially on some short inputs
/// (`a ? [a ? [a ? [` …) and does not react to cancellation while it does.
let private parseTimeout = TimeSpan.FromSeconds 20.0

/// Most interpolated strings in a file. Roslyn's lexer recurses for interpolated strings inside
/// interpolated strings, and takes quadratic time when they are unterminated.
let private maxInterpolations = 10_000

/// Most interpolated strings inside one interpolated string. Roslyn reads the text again for every
/// level, so deep nesting takes quadratic time.
let private maxNestedInterpolations = 200

/// Stack for parsing: enough for everything within the limits above.
let private parserStackSize = 256 * 1024 * 1024

let private count (character: char) (text: string) = text.AsSpan().Count character

/// How many `$"` and `$@"` a text contains.
let private interpolationStarts (text: string) =
    text.AsSpan().Count("$\"".AsSpan()) + text.AsSpan().Count("$@\"".AsSpan())

/// Whether brackets nest deeper than `maxNesting`. Works on Roslyn's tokens, so brackets in
/// comments and strings cannot distort the count. The holes of an interpolated string are inside
/// one token, so there every opening bracket counts as a level.
let private nestsTooDeeply (text: string) (options: CSharpParseOptions) : bool =
    interpolationStarts text > maxInterpolations
    || (let mutable parens = 0
        let mutable brackets = 0
        let mutable braces = 0
        let mutable angles = 0

        let close depth = max 0 (depth - 1)

        SyntaxFactory.ParseTokens(text, options = options)
        |> Seq.exists (fun token ->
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

/// Runs a function on a thread with a large stack. None when it takes longer than `parseTimeout`:
/// .NET cannot stop a thread, so it is left behind as a background thread, which ends with the process.
let private onParserThread (work: unit -> 'T) : 'T option =
    let completion = TaskCompletionSource<'T>()

    let body () =
        try
            completion.SetResult(work ())
        with ex ->
            completion.SetException ex

    let thread = Thread(body, parserStackSize)
    thread.IsBackground <- true
    thread.Start()

    if thread.Join parseTimeout then
        Some(completion.Task.GetAwaiter().GetResult())
    else
        None

/// Scans one parse of the text. Also says whether the parser gave up on part of it.
let private scanParsed (path: string) (text: string) (options: CSharpParseOptions) : Occurrence list * bool =
    let tree = CSharpSyntaxTree.ParseText(text, options)
    let root = tree.GetRoot()
    let found, tokens = walk root
    let locate = locator path text
    // Hostile input can repeat a long snippet per occurrence; keep one copy of each.
    let interned = Dictionary<string, string>()

    let intern (s: string) =
        match interned.TryGetValue s with
        | true, existing -> existing
        | _ ->
            interned[s] <- s
            s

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
            for f in found do
                {
                    RuleId = f.RuleId
                    Location = locate f.Anchor
                    Snippet = intern (snippet f.Parts)
                    EnclosingSymbol = f.Symbol
                    Message = intern $"{f.Title}: {excerpt f.Parts}"
                }
        ]

    // CS8078: the parser's recursion limit; the rest of the file is one skipped token.
    let gaveUp =
        root.ContainsDiagnostics
        && tree.GetDiagnostics() |> Seq.exists (fun d -> d.Id = "CS8078")

    occurrences, gaveUp

/// How much of a file one parse covered.
type private Outcome =
    | Complete
    | TooDeep
    | TimedOut

let private scanOnce (path: string) (text: string) (symbols: string list) : Occurrence list * Outcome =
    let options =
        CSharpParseOptions(LanguageVersion.Preview, DocumentationMode.None, SourceCodeKind.Regular, symbols)

    onParserThread (fun () ->
        if nestsTooDeeply text options then
            [], true
        else
            scanParsed path text options)
    |> Option.map (fun (occurrences, gaveUp) -> occurrences, (if gaveUp then TooDeep else Complete))
    |> Option.defaultValue ([], TimedOut)

/// Every symbol tested by an `#if` or `#elif`, including nested ones in inactive code, which Roslyn
/// does not parse. White space and identifiers follow Roslyn's rules, not .NET's.
let private conditionalSymbols (text: string) : string list =
    let afterSpace (line: string) =
        match line |> Seq.tryFindIndex (SyntaxFacts.IsWhitespace >> not) with
        | Some i -> line.Substring i
        | None -> ""

    let condition (line: string) =
        let line = afterSpace line

        if line.StartsWith '#' then
            let directive = afterSpace (line.Substring 1)

            [ "if"; "elif" ]
            |> List.tryFind (fun keyword -> directive.StartsWith(keyword, StringComparison.Ordinal))
            |> Option.map (fun keyword -> directive.Substring keyword.Length)
        else
            None

    if not (text.Contains '#') then
        []
    else
        text.Split('\n', '\r', '\u0085', '\u2028', '\u2029')
        |> Seq.choose condition
        |> Seq.collect SyntaxFactory.ParseTokens
        |> Seq.filter (fun token -> token.IsKind SyntaxKind.IdentifierToken)
        |> Seq.map (fun token -> token.ValueText)
        |> Seq.distinct
        |> List.ofSeq

/// Scans a C# source text for CG001, CG002 and CG010–CG015. Text behind `#if` is scanned twice,
/// with none and with all of the tested symbols defined, so both sides of a simple condition are seen.
let scan: Scanner =
    fun path text ->
        let merge first second =
            first @ second
            |> List.distinctBy (fun (o: Occurrence) ->
                struct (o.RuleId, o.Location.StartLine, o.Location.StartColumn, o.Snippet))
            |> List.sortBy (fun o -> o.Location.StartLine, o.Location.StartColumn)

        let occurrences, outcome =
            match scanOnce path text [] with
            | plain, Complete ->
                match onParserThread (fun () -> conditionalSymbols text) with
                | None -> plain, TimedOut
                | Some [] -> plain, Complete
                | Some symbols ->
                    let defined, outcome = scanOnce path text symbols
                    merge plain defined, outcome
            // A file that was refused is not looked at further: its text may be hostile to the lexer.
            | refused -> refused

        {
            Occurrences = occurrences
            Skipped =
                match outcome with
                | Complete -> None
                | TooDeep -> Some "code is nested too deeply to parse; not scanned completely"
                | TimedOut -> Some "code takes too long to parse; not scanned completely"
            TimedOut = (outcome = TimedOut)
        }
