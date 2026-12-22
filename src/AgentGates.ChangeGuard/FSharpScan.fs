/// Pure F# scanner: source text to occurrences. Untyped syntax tree only: no type checking.
/// Input may be hostile, so the tree is walked once with an explicit stack and no step per
/// occurrence depends on how deep the tree is.
module AgentGates.ChangeGuard.FSharpScan

open System
open System.Collections.Generic
open System.Text
open System.Text.RegularExpressions
open System.Threading
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Syntax
open FSharp.Compiler.SyntaxTrivia
open FSharp.Compiler.Text
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.Scanning
open AgentGates.ChangeGuard.Settings
open AgentGates.ChangeGuard.TestDiscovery

/// A piece of an occurrence's snippet.
type private Part =
    | Literal of string
    | Source of range

/// An occurrence before its snippet and location are computed.
type private Found =
    {
        RuleId: string
        Start: pos
        End: pos
        Parts: Part list
        Symbol: string
        Title: string
        CountOnly: bool
    }

/// The syntax that can contain itself, so that must be walked with the explicit stack.
type private Node =
    | Expr of SynExpr
    | Pat of SynPat
    | SimplePat of SynSimplePat
    /// `context` is the snippet for an `obj` in the type; when None, it is the type itself.
    | Type of SynType * context: Part list option
    | Decl of SynModuleDecl
    | SigDecl of SynModuleSigDecl
    | TypeDefn of SynTypeDefn
    | TypeSig of SynTypeDefnSig
    | Member of SynMemberDefn
    | MemberSig of SynMemberSig

// ---- Names ----

let private dotted (idents: Ident list) =
    idents |> Seq.map (fun i -> i.idText) |> String.concat "."

/// The last name, and the one before it or "".
let private lastNames (SynLongIdent(id = idents)) : string * string =
    match List.tryLast idents with
    | None -> "", ""
    | Some last when idents.Length = 1 -> "", last.idText
    | Some last -> (List.item (idents.Length - 2) idents).idText, last.idText

/// The name of the value or function an expression refers to, without type arguments.
let private nameOf (expr: SynExpr) : (string * string) option =
    match expr with
    | SynExpr.Ident ident
    | SynExpr.TypeApp(expr = SynExpr.Ident ident) -> Some("", ident.idText)
    | SynExpr.LongIdent(longDotId = name)
    | SynExpr.TypeApp(expr = SynExpr.LongIdent(longDotId = name)) -> Some(lastNames name)
    | _ -> None

/// Steps taken into nested syntax to recognize a construct. Bounded, because syntax in hostile
/// input can be as deep as the file is long.
let private maxSteps = 50

/// The name a pattern on the left of '=' declares, or "".
let private declaredName (pattern: SynPat) : string =
    let rec name pattern steps =
        match pattern with
        | SynPat.Named(ident = SynIdent(ident, _)) -> ident.idText
        | SynPat.LongIdent(longDotId = ids) -> snd (lastNames ids)
        | SynPat.Typed(pat = p)
        | SynPat.Attrib(pat = p)
        | SynPat.Paren(pat = p) when steps > 0 -> name p (steps - 1)
        | _ -> ""

    name pattern maxSteps

let private nested (scope: string) (name: string) =
    if name = "" then scope else nestedSymbol scope name

// ---- Rules ----

let private throwing =
    set [ "failwith"; "failwithf"; "invalidOp"; "invalidArg"; "nullArg"; "raise" ]

/// What a walk needs to know about the file.
type private FileInfo =
    {
        InTests: bool
        IsAssertion: string -> bool
        /// Names declared with `module O = …`, which may stand for a module of FSharp.Core, with the
        /// name that each stands for.
        Abbreviations: Map<string, string>
        /// Names declared with `type F = Xunit.FactAttribute`, likewise.
        TypeAbbreviations: Map<string, string>
    }

/// The rule and message title for using a function of FSharp.Core.
let private functionRule (file: FileInfo) (qualifier: string, name: string) : (string * string) option =
    let isIn coreModule =
        qualifier = ""
        || qualifier = coreModule
        || file.Abbreviations.ContainsKey qualifier

    match name with
    | "defaultof" when isIn "Unchecked" -> Some("CG020", "unchecked default value")
    | "unbox" when isIn "Operators" -> Some("CG021", "downcast")
    // What `unbox` is compiled to.
    | "UnboxGeneric"
    | "UnboxFast" -> Some("CG021", "downcast")
    | "box" when isIn "Operators" -> Some("CG024", "value used as obj")
    | _ when not file.InTests && throwing.Contains name && isIn "Operators" -> Some("CG023", "throws an exception")
    | _ -> None

let private isObj (SynLongIdent(id = idents)) =
    match idents with
    | [ ident ] -> ident.idText = "obj"
    | [ ns; ident ] -> ns.idText = "System" && ident.idText = "Object"
    | _ -> false

/// Whether a pattern matches everything without naming it, like `_` or `_, _`.
let private isWildcard (pattern: SynPat) =
    let rec check pattern steps =
        match pattern with
        | SynPat.Wild _ -> true
        | _ when steps = 0 -> false
        | SynPat.Paren(pat = p)
        | SynPat.Typed(pat = p)
        | SynPat.Attrib(pat = p) -> check p (steps - 1)
        // `a | b | _` nests to the left, so the last alternative is looked at first.
        | SynPat.Or(lhsPat = left; rhsPat = right) -> check right (steps - 1) || check left (steps - 1)
        | SynPat.As(lhsPat = left) -> check left (steps - 1)
        | SynPat.Tuple(elementPats = elements) ->
            List.forall
                (function
                | SynPat.Wild _ -> true
                | _ -> false)
                elements
        | _ -> false

    check pattern maxSteps

/// Whether the body of a wildcard case does nothing useful: `()`, `failwith …`, `Unchecked.defaultof`.
let private isHollow (file: FileInfo) (body: SynExpr) =
    let rec check expr steps =
        match expr with
        | SynExpr.Const(constant = SynConst.Unit) -> true
        | _ when steps = 0 -> false
        | SynExpr.Paren(expr = e)
        | SynExpr.Typed(expr = e) -> check e (steps - 1)
        | SynExpr.App(isInfix = false; funcExpr = f) -> check f (steps - 1)
        | _ ->
            match nameOf expr with
            | Some(qualifier, ("failwith" | "failwithf" | "defaultof" as name)) ->
                // As outside of tests, where `failwith` has no rule.
                (functionRule { file with InTests = false } (qualifier, name)).IsSome
            | _ -> false

    check body maxSteps

let private nowarnCodes (directive: string) : string list =
    let directive = directive.Substring(min directive.Length "#nowarn".Length)

    let normalize (code: string) =
        let digits =
            if code.StartsWith("FS", StringComparison.OrdinalIgnoreCase) then
                code.Substring 2
            else
                code

        match Int32.TryParse(digits, Globalization.NumberStyles.None, Globalization.CultureInfo.InvariantCulture) with
        | true, n -> "FS" + n.ToString("D4", Globalization.CultureInfo.InvariantCulture)
        | _ -> code

    let comment = directive.IndexOf("//", StringComparison.Ordinal)

    (if comment < 0 then
         directive
     else
         directive.Substring(0, comment))
        .Split((null: char array), StringSplitOptions.RemoveEmptyEntries)
    |> Seq.map (fun code -> normalize (code.Trim('"', '@')))
    |> List.ofSeq
    |> function
        | [] -> [ "(no code)" ]
        | codes -> codes

/// What a comment tells F# analyzers to ignore.
type private Ignoring =
    /// One text for each code: the command and the code.
    | Codes of string list
    /// The same, but only when the region has an end.
    | RegionStart of string list
    | RegionEnd

/// The commands of the SDK of the analyzers (0.43), with its white space and case, in the order in which it looks for
/// them anywhere in a line.
let private ignoreCommands =
    [ "ignore-line-next"; "ignore-line"; "ignore-file"; "ignore-region-start" ]
    |> List.map (fun command ->
        command,
        Regex($@"fsharpanalyzer:\s{command}\s(.*)", RegexOptions.CultureInvariant ||| RegexOptions.NonBacktracking))

let private ignoreRegionEnd =
    Regex(@"fsharpanalyzer:\signore-region-end", RegexOptions.CultureInvariant ||| RegexOptions.NonBacktracking)

let private ignorePrefix = "fsharpanalyzer: "

/// Whether an occurrence is a comment that silences F# analyzers.
let isAnalyzerComment (o: Occurrence) : bool =
    o.RuleId = "CG001"
    && o.Snippet.StartsWith(ignorePrefix, StringComparison.Ordinal)

let private ignoringOf (line: string) : Ignoring option =
    let codes (command: string) (text: string) =
        text.Split(',', StringSplitOptions.TrimEntries ||| StringSplitOptions.RemoveEmptyEntries)
        |> Seq.distinct
        |> Seq.map (fun code -> $"{ignorePrefix}{command} {code}")
        |> List.ofSeq

    ignoreCommands
    |> List.tryPick (fun (command, pattern) ->
        let found = pattern.Match line

        if not found.Success then
            None
        elif command = "ignore-region-start" then
            Some(RegionStart(codes command found.Groups[1].Value))
        else
            Some(Codes(codes command found.Groups[1].Value)))
    |> Option.orElseWith (fun () ->
        if ignoreRegionEnd.IsMatch line then
            Some RegionEnd
        else
            None)

/// The lines of a text as the SDK looks them up. A lone '\r' ends one here, but not for the compiler, whose line
/// numbers it uses, so it can take another line for that of a comment.
let private linesOfSdk (text: string) : string array =
    use reader = new IO.StringReader(text)

    Seq.initInfinite (fun _ -> reader.ReadLine())
    |> Seq.takeWhile (isNull >> not)
    |> Array.ofSeq

// ---- Tests ----

/// Something that skips or focuses tests.
type private Mark =
    {
        Span: range
        /// The name of the test, list, function or type it is attached to.
        Owner: string
        Symbol: string
        IsFocus: bool
    }

/// What is around a node.
type private Context =
    {
        Scope: string
        /// The modules around the node, without types, functions and values.
        Module: string
        /// The test, function or type around the node.
        Owner: string
        /// The test around the node, when the file is a test file.
        Test: TestBuilder<range, Mark> option
        /// What skips, or focuses, all tests around the node.
        Skip: Mark option
        Focus: Mark option
        /// The list of names and functions in a call of `testFixture` around the node.
        Fixture: range option
        /// Quoted code does not run.
        IsQuoted: bool
    }

/// Expecto's functions that make one test.
let private testFunctions =
    set
        [
            "testCase"
            "testCaseAsync"
            "testCaseTask"
            "testCaseWithCancel"
            "testProperty"
            "testPropertyWithConfig"
            "testPropertyWithConfigs"
            "testPropertyWithConfigStdGen"
            "testPropertyWithConfigsStdGen"
            "testTheory"
            "testTheoryAsync"
            "testTheoryTask"
        ]

/// Expecto's computation expressions that make one test. `test` is also a function of Unquote.
let private testBuilders = set [ "test"; "testAsync"; "testTask" ]

/// Expecto's functions that make a test of every pair of a name and a function in a list. They have no
/// pending or focused forms.
let private fixtureFunctions =
    set [ "testFixture"; "testFixtureAsync"; "testFixtureTask"; "testParam" ]

/// What an Expecto function makes.
type private ExpectoForm =
    | SingleTest
    | TestList

/// How the tests of an Expecto function run.
type private Running =
    | Normally
    | Pending
    | FocusedOnly

/// The kind of an Expecto function, from its name: `ptestCase` is a pending `testCase`.
let private expectoForm (name: string) : (ExpectoForm * Running) option =
    let plain (name: string) =
        if testFunctions.Contains name || testBuilders.Contains name then
            Some SingleTest
        elif name = "testList" then
            Some TestList
        else
            None

    match plain name with
    | Some form -> Some(form, Normally)
    | None when name.Length > 1 ->
        let rest = name.Substring 1

        match name[0], plain rest with
        | 'p', Some form -> Some(form, Pending)
        | 'f', Some form -> Some(form, FocusedOnly)
        // Focused, with a fixed seed.
        | 'e', Some form when rest.StartsWith("testProperty", StringComparison.Ordinal) -> Some(form, FocusedOnly)
        | _ -> None
    | None -> None

/// The last name that a name stands for.
let private resolveLast (abbreviations: Map<string, string>) (name: string) =
    match abbreviations.TryFind name with
    | Some target -> target.Substring(target.LastIndexOf '.' + 1)
    | None -> name

/// Whether a qualifier can be Expecto's, or there is none.
let private isExpecto (file: FileInfo) (qualifier: string) =
    match resolveLast file.Abbreviations qualifier with
    | ""
    | "Expecto"
    | "Tests"
    | "ExpectoFsCheck" -> true
    | _ -> false

/// The function and all arguments of a call, also when some come through `<|` or `|>`.
let private application (expr: SynExpr) : SynExpr * SynExpr list =
    let rec unwind expr arguments steps =
        match expr with
        | _ when steps = 0 -> expr, arguments
        | SynExpr.App(funcExpr = SynExpr.App(isInfix = true; funcExpr = operator; argExpr = left); argExpr = right) ->
            match nameOf operator with
            | Some(_, "op_PipeLeft") -> unwind left (right :: arguments) (steps - 1)
            | Some(_, "op_PipeRight") -> unwind right (left :: arguments) (steps - 1)
            | _ -> expr, arguments
        | SynExpr.App(isInfix = false; funcExpr = f; argExpr = argument) -> unwind f (argument :: arguments) (steps - 1)
        | SynExpr.Paren(expr = inner) -> unwind inner arguments (steps - 1)
        | _ -> expr, arguments

    unwind expr [] maxSteps

/// `%d`, `%-5.2f` and so on, and `%%`.
let private formatSpecifier =
    RegularExpressions.Regex(
        @"%(?:%|[-+0 #]*[0-9*]*(?:\.[0-9*]+)?[A-Za-z])",
        RegularExpressions.RegexOptions.NonBacktracking
        ||| RegularExpressions.RegexOptions.CultureInvariant
    )

/// The text of a test's name, with `*` for each part that is computed. None when it is all computed.
let private literalName (expr: SynExpr) : string option =
    let format (text: string) =
        formatSpecifier.Replace(text, (fun (m: RegularExpressions.Match) -> if m.Value = "%%" then "%" else "*"))

    let rec name expr steps : string =
        match expr with
        | _ when steps = 0 -> "*"
        | SynExpr.Const(constant = SynConst.String(text = text)) -> text
        | SynExpr.InterpolatedString(contents = parts) ->
            parts
            |> List.map (fun part ->
                match part with
                | SynInterpolatedStringPart.String(value = text) -> format text
                | SynInterpolatedStringPart.FillExpr _ -> "*")
            |> String.concat ""
        | SynExpr.Paren(expr = inner)
        | SynExpr.Typed(expr = inner) -> name inner (steps - 1)
        | SynExpr.App(funcExpr = SynExpr.App(isInfix = true; funcExpr = operator; argExpr = left); argExpr = right) when
            nameOf operator = Some("", "op_Addition")
            ->
            name left (steps - 1) + name right (steps - 1)
        | SynExpr.App _ ->
            match application expr with
            | f, SynExpr.Const(constant = SynConst.String(text = text)) :: _ when
                nameOf f |> Option.exists (fun (_, name) -> name = "sprintf")
                ->
                format text
            | _ -> "*"
        | _ -> "*"

    // `%d{x}` gives two in a row.
    let sb = StringBuilder()

    for c in name expr maxSteps do
        if c <> '*' || sb.Length = 0 || sb[sb.Length - 1] <> '*' then
            sb.Append c |> ignore

    match sb.ToString() with
    | "*" -> None
    | text -> Some(truncate maxSnippet text)

/// The names in front of and in a call, without arguments, such as `x`, `Should()`, `Be`. Anything
/// else that a member is called on is `_`.
let private calleeOf (file: FileInfo) (expr: SynExpr) : string list =
    let rec collect expr suffix names steps =
        let withNames (idents: Ident list) =
            let last = idents.Length - 1

            (idents
             |> List.mapi (fun i ident -> prefix maxExcerpt ident.idText + (if i = last then suffix else "")))
            @ names

        match expr with
        | _ when steps = 0 -> "_" :: names
        | SynExpr.Ident ident -> withNames [ ident ]
        | SynExpr.LongIdent(longDotId = SynLongIdent(id = idents)) ->
            match List.truncate maxSteps idents with
            | first :: (_ :: _ as rest) when file.Abbreviations.ContainsKey first.idText ->
                file.Abbreviations[first.idText] :: withNames rest
            | idents -> withNames idents
        | SynExpr.DotGet(expr = inner; longDotId = SynLongIdent(id = idents)) ->
            collect inner "" (withNames (List.truncate maxSteps idents)) (steps - 1)
        | SynExpr.App(isInfix = false; funcExpr = f) -> collect f "()" names (steps - 1)
        | SynExpr.TypeApp(expr = inner)
        | SynExpr.Paren(expr = inner) -> collect inner suffix names (steps - 1)
        | _ -> "_" :: names

    collect expr "" [] maxSteps

/// Whether the argument of a test's attribute skips the test: `Skip = "reason"`, but not `Skip = null`.
let private skips (argument: SynExpr) =
    match argument with
    | SynExpr.App(funcExpr = SynExpr.App(isInfix = true; argExpr = SynExpr.Ident name); argExpr = value) ->
        isSkipArgument name.idText
        && (match value with
            | SynExpr.Null _
            | SynExpr.Const(constant = SynConst.Bool false) -> false
            | _ -> true)
    | _ -> false

let private argumentsOf (attribute: SynAttribute) : SynExpr list =
    match attribute.ArgExpr with
    | SynExpr.Paren(expr = SynExpr.Tuple(exprs = arguments)) -> arguments
    | SynExpr.Paren(expr = argument)
    | argument -> [ argument ]

/// What one walk over the tree finds.
type private Contents =
    {
        Found: List<Found>
        Tests: List<TestBuilder<range, Mark>>
        Marks: List<Mark>
    }

/// Finds the tests of a file, and what is inside each, while the tree is walked.
type private TestFinder(file: FileInfo) =
    let tests = List<TestBuilder<range, Mark>>()
    let marks = List<Mark>()

    let mark (symbol: string) (span: range) (owner: string) isFocus =
        let mark =
            {
                Span = span
                Owner = owner
                Symbol = symbol
                IsFocus = isFocus
            }

        marks.Add mark
        mark

    let isQuotation argument =
        match argument with
        | SynExpr.Quote _
        | SynExpr.Paren(expr = SynExpr.Quote _) -> true
        | _ -> false

    let addTest (context: Context) identity (anchor: range) (body: range) : Context =
        let test =
            {
                Identity = identity
                Name = context.Owner
                Anchor = anchor
                Body = body
                Assertions = HashSet()
                Skip = context.Skip
                Focus = context.Focus
            }

        tests.Add test
        { context with Test = Some test }

    /// The context inside an Expecto function.
    let enterExpecto (context: Context) (expr: SynExpr) : Context =
        let f, arguments = application expr

        match nameOf f with
        | Some(qualifier, name) when isExpecto file qualifier ->
            match expectoForm name, arguments with
            | None, [ _; list ] when fixtureFunctions.Contains name ->
                { context with
                    Fixture = Some list.Range
                }
            | None, _
            | _, [] -> context
            // Unquote's `test <@ … @>`, or something else that is called `test`.
            | Some(SingleTest, _), first :: rest when
                testBuilders.Contains(name.TrimStart('p', 'f'))
                && (rest.IsEmpty || isQuotation first)
                ->
                context
            | Some(form, running), _ ->
                // The name is the first argument, but for properties with a configuration.
                let title =
                    arguments
                    |> List.truncate 4
                    |> List.tryPick literalName
                    |> Option.defaultValue "*"

                let symbol = nestedSymbol context.Module ("\"" + title + "\"")

                let mark () =
                    Some(mark symbol f.Range title (running = FocusedOnly))

                let inside =
                    match running with
                    | Normally -> { context with Owner = title }
                    | Pending ->
                        { context with
                            Owner = title
                            Skip = mark ()
                        }
                    | FocusedOnly ->
                        { context with
                            Owner = title
                            Focus = mark ()
                        }

                match form with
                | TestList -> inside
                | SingleTest -> addTest inside symbol f.Range expr.Range
        | _ -> context

    /// The context inside a declaration with attributes. `anchor` is its name when it can be a test.
    let enterDeclaration (context: Context) owner (anchor: range option) (body: range) (lists: SynAttributeList list) =
        let items =
            [
                for list in lists do
                    for a in list.Attributes do
                        a, resolveLast file.TypeAbbreviations (snd (lastNames a.TypeName))
            ]

        let hasPositional a =
            argumentsOf a
            |> List.exists (fun argument ->
                match argument with
                | SynExpr.Const(constant = SynConst.Unit)
                | SynExpr.App(funcExpr = SynExpr.App(isInfix = true; argExpr = SynExpr.Ident _)) -> false
                | _ -> true)

        let isTest =
            anchor.IsSome
            && items |> List.exists (fun (a, name) -> isTestAttribute name (hasPositional a))

        let marked isFocus choose =
            items
            |> List.filter choose
            |> List.map (fun (a, _) -> mark context.Scope a.Range owner isFocus)
            |> List.tryHead

        let skip =
            marked false (fun (a, name) ->
                isSkipAttribute name
                || name = "PTests"
                || name = "PTestsAttribute"
                || (isTest && argumentsOf a |> List.exists skips))

        let focus =
            marked true (fun (_, name) -> name = "FTests" || name = "FTestsAttribute")

        let inside =
            { context with
                Owner = owner
                Skip = Option.orElse context.Skip skip
                Focus = Option.orElse context.Focus focus
            }

        match anchor with
        | Some anchor when isTest -> addTest inside context.Scope anchor body
        | _ -> inside

    /// The context inside a node of a test file. `context` has its new scope already.
    member _.Enter(context: Context, node: Node) : Context =
        let binding (SynBinding(attributes = a; headPat = head; range = range)) =
            enterDeclaration context (declaredName head) (Some head.Range) range a

        let typeLike (SynComponentInfo(attributes = a; longId = name)) range =
            enterDeclaration context (dotted name) None range a

        match node with
        | Expr(SynExpr.Quote _) -> { context with IsQuoted = true }
        // A test inside a test does not run.
        | Expr(SynExpr.App _ as e) when context.Test.IsNone && not context.IsQuoted -> enterExpecto context e
        // `"name", fun … -> …` in the list of a fixture.
        | Expr(SynExpr.Tuple(exprs = [ name; _ ]; range = range)) when
            context.Test.IsNone
            && not context.IsQuoted
            && context.Fixture
               |> Option.exists (fun list -> Range.rangeContainsRange list range)
            ->
            match literalName name with
            | Some title ->
                let inside = { context with Owner = title }
                addTest inside (nestedSymbol context.Module ("\"" + title + "\"")) name.Range range
            | None -> context
        | Decl(SynModuleDecl.Let(bindings = [ b ]))
        | Member(SynMemberDefn.Member(memberDefn = b)) -> binding b
        | Decl(SynModuleDecl.NestedModule(moduleInfo = info; range = range)) ->
            { typeLike info range with
                Module = context.Scope
            }
        | TypeDefn(SynTypeDefn(typeInfo = info; range = range)) -> typeLike info range
        | Decl(SynModuleDecl.NamespaceFragment(SynModuleOrNamespace(attribs = a; range = range))) ->
            enterDeclaration context "" None range a
        // [<assembly: Ignore>]
        | Decl(SynModuleDecl.Attributes(attributes = a; range = range)) ->
            enterDeclaration context "assembly" None range a
        | _ -> context

    /// A function or member that is used: an assertion inside a test, or a skip, also in other functions,
    /// which a test may call.
    member _.Use(context: Context, callee: SynExpr) : unit =
        let skip () =
            let mark = mark context.Scope callee.Range context.Owner false

            context.Test
            |> Option.iter (fun test -> test.Skip <- Option.orElse (Some mark) test.Skip)

        let qualifier, name =
            match callee with
            | SynExpr.DotGet(longDotId = name) -> lastNames name
            | _ -> nameOf callee |> Option.defaultValue ("", "")

        match name with
        | _ when context.IsQuoted -> ()
        | ""
        // `x.Should()` only starts an assertion.
        | "Should" -> ()
        | "skiptest"
        | "skiptestf" when isExpecto file qualifier -> skip ()
        | _ when isSkipCall (resolveLast file.Abbreviations qualifier) name -> skip ()
        | _ ->
            match context.Test with
            | Some test when file.IsAssertion(String.Join('.', calleeOf file callee)) ->
                // Where the last name ends: `x.Should().Be` starts where `x.Should` does.
                let position =
                    match callee with
                    | SynExpr.TypeApp(expr = inner) -> inner.Range.End
                    | _ -> callee.Range.End

                test.Assertions.Add(struct (position.Line, position.Column)) |> ignore
            | _ -> ()

    /// `test <@ … @>`: the quotation is an argument, whichever way it is given.
    member _.Call(context: Context, expr: SynExpr) : unit =
        match context.Test with
        | Some test when not context.IsQuoted ->
            let f, arguments = application expr

            match nameOf f with
            | Some(_, name) when List.exists isQuotation arguments && file.IsAssertion(name + " <@ @>") ->
                test.Assertions.Add(struct (f.Range.End.Line, f.Range.End.Column)) |> ignore
            | _ -> ()
        | _ -> ()

    member _.Tests = tests
    member _.Marks = marks

// ---- Walking ----

/// Walks the declarations once. The occurrences are in no particular order, and syntax that the
/// parser puts in the tree twice is reported twice.
let private walk
    (cancellation: CancellationToken)
    (file: FileInfo)
    (roots: (string * Node) list)
    (textBetween: pos -> pos -> string)
    : Contents =
    let found = List<Found>()
    let finder = TestFinder file
    let pending = Stack<struct (Context * Node)>()

    for scope, node in roots do
        let context =
            {
                Scope = scope
                Module = scope
                Owner = ""
                Test = None
                Skip = None
                Focus = None
                Fixture = None
                IsQuoted = false
            }

        pending.Push(struct (context, node))

    /// Handles one node: reports what it is and pushes what it contains.
    let visit (context: Context) (node: Node) =
        let scope = context.Scope
        let push node = pending.Push(struct (context, node))
        let expr e = push (Expr e)
        let pat p = push (Pat p)
        let typ t = push (Type(t, None))
        let exprs = List.iter expr
        let types = List.iter typ
        let exprOption = Option.iter expr

        let reportAs countOnly ruleId (startPos: pos) (endPos: pos) parts title =
            found.Add
                {
                    RuleId = ruleId
                    Start = startPos
                    End = endPos
                    Parts = parts
                    Symbol = scope
                    Title = title
                    CountOnly = countOnly
                }

        let report = reportAs false

        let attributes (lists: SynAttributeList list) =
            for list in lists do
                for a in list.Attributes do
                    expr a.ArgExpr

                    match snd (lastNames a.TypeName) with
                    | "SuppressMessage"
                    | "SuppressMessageAttribute" ->
                        let isJustification argument =
                            match argument with
                            | SynExpr.App(funcExpr = SynExpr.App(isInfix = true; argExpr = SynExpr.Ident name)) ->
                                name.idText = "Justification"
                            | _ -> false

                        let arguments =
                            match a.ArgExpr with
                            | SynExpr.Paren(expr = SynExpr.Tuple(exprs = arguments)) -> arguments
                            | argument -> [ argument ]
                            |> List.filter (isJustification >> not)
                            |> List.collect (fun argument -> [ Literal ","; Source argument.Range ])

                        report
                            "CG002"
                            a.Range.Start
                            a.Range.End
                            (Literal "SuppressMessage" :: arguments)
                            "new suppression"
                    | _ -> ()

        /// A type that belongs to a name, so that `a: obj` and `b: obj` differ.
        let typeOf (name: Part) (t: SynType) =
            match name with
            | Literal "" -> typ t
            | _ -> push (Type(t, Some [ name; Literal ":"; Source t.Range ]))

        /// The type in `new T(…)`. Creating an `obj`, usually as a lock, gives up no type safety.
        let createdType (t: SynType) =
            match t with
            | SynType.LongIdent name when isObj name -> ()
            | _ -> typ t

        let constraints (items: SynTypeConstraint list) =
            for item in items do
                match item with
                | SynTypeConstraint.WhereTyparDefaultsToType(typeName = t)
                | SynTypeConstraint.WhereTyparSubtypeOfType(typeName = t)
                | SynTypeConstraint.WhereSelfConstrained(selfConstraint = t) -> typ t
                | SynTypeConstraint.WhereTyparSupportsMember(typars = t; memberSig = m) ->
                    typ t
                    push (MemberSig m)
                | SynTypeConstraint.WhereTyparIsEnum(typeArgs = ts)
                | SynTypeConstraint.WhereTyparIsDelegate(typeArgs = ts) -> types ts
                | SynTypeConstraint.WhereTyparIsValueType _
                | SynTypeConstraint.WhereTyparIsReferenceType _
                | SynTypeConstraint.WhereTyparIsUnmanaged _
                | SynTypeConstraint.WhereTyparSupportsNull _
                | SynTypeConstraint.WhereTyparNotSupportsNull _
                | SynTypeConstraint.WhereTyparIsComparable _
                | SynTypeConstraint.WhereTyparIsEquatable _ -> ()

        let typars (decls: SynTyparDecls option) =
            let each (items: SynTyparDecl list) =
                for SynTyparDecl(attributes = a; intersectionConstraints = ts) in items do
                    attributes a
                    types ts

            match decls with
            | None -> ()
            | Some(SynTyparDecls.PostfixList(decls = items; constraints = c)) ->
                each items
                constraints c
            | Some(SynTyparDecls.PrefixList(decls = items)) -> each items
            | Some(SynTyparDecls.SinglePrefix(decl = item)) -> each [ item ]

        let valTypars (SynValTyparDecls(typars = decls)) = typars decls

        let field (SynField(attributes = a; idOpt = name; fieldType = t; isMutable = isMutable; trivia = trivia)) =
            attributes a

            let nameParts =
                name
                |> Option.map (fun n -> Source n.idRange)
                |> Option.defaultValue (Literal "")

            typeOf nameParts t

            if isMutable then
                let start =
                    match trivia.MutableKeyword, name with
                    | Some keyword, _ -> keyword.Start
                    | None, Some name -> name.idRange.Start
                    | None, None -> t.Range.Start

                report "CG022" start t.Range.End [ Literal "mutable"; nameParts; Source t.Range ] "mutable field"

        let unionCase (SynUnionCase(attributes = a; caseType = kind)) =
            attributes a

            match kind with
            | SynUnionCaseKind.Fields fields -> List.iter field fields
            | SynUnionCaseKind.FullType(fullType = t) -> typ t

        let valSig (value: SynValSig) =
            let (SynValSig(
                attributes = a
                ident = SynIdent(ident, _)
                explicitTypeParams = typeParams
                synType = t
                isMutable = isMutable
                synExpr = e)) =
                value

            attributes a
            valTypars typeParams
            typeOf (Source ident.idRange) t
            exprOption e

            if isMutable then
                report
                    "CG022"
                    ident.idRange.Start
                    t.Range.End
                    [ Literal "val mutable"; Source ident.idRange ]
                    "mutable value"

        let binding (value: SynBinding) =
            let (SynBinding(
                isMutable = isMutable
                attributes = a
                headPat = head
                returnInfo = returnInfo
                expr = body
                trivia = trivia)) =
                value

            attributes a
            pat head

            match returnInfo, body with
            // The parser gives `extern` declarations a body that throws.
            | _ when trivia.LeadingKeyword.IsExtern ->
                returnInfo
                |> Option.iter (fun (SynBindingReturnInfo(typeName = t; attributes = a)) ->
                    attributes a
                    typeOf (Literal(declaredName head)) t)
            | Some(SynBindingReturnInfo(typeName = t; attributes = a)), _ ->
                attributes a
                typeOf (Literal(declaredName head)) t

                // The parser also wraps the body in the return type.
                match body with
                | SynExpr.Typed(expr = e; targetType = same) when Range.equals same.Range t.Range -> expr e
                | _ -> expr body
            | None, _ -> expr body

            if isMutable then
                report
                    "CG022"
                    trivia.LeadingKeyword.Range.Start
                    head.Range.End
                    [ Literal "let mutable"; Source head.Range ]
                    "mutable value"

        let interfaceImpl (SynInterfaceImpl(interfaceTy = t; bindings = bindings; members = members)) =
            typ t
            List.iter binding bindings
            members |> List.iter (Member >> push)

        let clauses (items: SynMatchClause list) =
            for SynMatchClause(pat = p; whenExpr = guard; resultExpr = body) in items do
                pat p
                exprOption guard
                expr body

        /// CG025 counts every match with a wildcard case, so that a wildcard is only new when its
        /// match had none before, and reports those with a hollow body.
        let matchRule (identity: Part list) (items: SynMatchClause list) =
            items
            |> List.tryFind (fun (SynMatchClause(pat = p; whenExpr = guard)) -> guard.IsNone && isWildcard p)
            |> Option.iter (fun (SynMatchClause(pat = p; resultExpr = body)) ->
                reportAs
                    (not (isHollow file body))
                    "CG025"
                    p.Range.Start
                    body.Range.End
                    identity
                    "wildcard case hides the cases that are not handled")

        let spread (SynExprSpread(expr = e)) = expr e

        let simpleRepr (repr: SynTypeDefnSimpleRepr) =
            match repr with
            | SynTypeDefnSimpleRepr.Union(unionCases = cases) -> List.iter unionCase cases
            | SynTypeDefnSimpleRepr.Enum(cases = cases) ->
                for SynEnumCase(attributes = a; valueExpr = e) in cases do
                    attributes a
                    expr e
            | SynTypeDefnSimpleRepr.Record(recordFieldsAndSpreads = fields) ->
                for item in fields do
                    match item with
                    | SynFieldOrSpread.Field f -> field f
                    | SynFieldOrSpread.Spread(SynTypeSpread(ty = t)) -> typ t
            | SynTypeDefnSimpleRepr.General(
                inherits = inherits; slotsigs = slots; fields = fields; implicitCtorSynPats = p) ->
                for t, _, _ in inherits do
                    typ t

                for slot, _ in slots do
                    valSig slot

                List.iter field fields
                Option.iter pat p
            | SynTypeDefnSimpleRepr.TypeAbbrev(rhsType = t) -> typ t
            | SynTypeDefnSimpleRepr.Exception(SynExceptionDefnRepr(attributes = a; caseName = case)) ->
                attributes a
                unionCase case
            | SynTypeDefnSimpleRepr.LibraryOnlyILAssembly _
            | SynTypeDefnSimpleRepr.None _ -> ()

        let exceptionRepr (SynExceptionDefnRepr(attributes = a; caseName = case)) =
            attributes a
            unionCase case

        let typeInfo (SynComponentInfo(attributes = a; typeParams = decls; constraints = c)) =
            attributes a
            typars decls
            constraints c

        /// Uses of a value or function, with the snippet for it.
        let functionUse (name: SynExpr) (whole: range) =
            if file.InTests then
                finder.Use(context, name)

            match nameOf name |> Option.bind (functionRule file) with
            | Some(ruleId, title) -> report ruleId name.Range.Start name.Range.End [ Source whole ] title
            | None -> ()

        match node with
        | Expr e ->
            match e with
            | SynExpr.App(funcExpr = f; argExpr = argument; range = range) ->
                expr argument

                if file.InTests then
                    finder.Call(context, e)

                match nameOf f, f with
                | Some(_, "defaultof"), _
                | None, _ -> expr f
                | Some _, _ ->
                    functionUse f range

                    match f with
                    | SynExpr.TypeApp(typeArgs = ts) -> types ts
                    | _ -> ()
            | SynExpr.TypeApp(expr = f; typeArgs = ts; range = range) ->
                types ts

                match nameOf f with
                | Some _ -> functionUse e range
                | None -> expr f
            | SynExpr.Ident _
            | SynExpr.LongIdent _ -> functionUse e e.Range
            | SynExpr.DotGet(expr = inner) ->
                expr inner

                if file.InTests then
                    finder.Use(context, e)
            | SynExpr.Downcast(expr = inner; targetType = t; range = range) ->
                expr inner
                typ t
                // Point at the operator: the expression before it can span many lines.
                let between = textBetween inner.Range.End t.Range.Start
                let start = inner.Range.End

                let operator =
                    match between.LastIndexOf(":?>", StringComparison.Ordinal) with
                    | -1 -> start
                    | i ->
                        match between.LastIndexOf('\n', i) with
                        | -1 -> Position.mkPos start.Line (start.Column + i)
                        | lineEnd ->
                            let line = start.Line + between.AsSpan(0, i).Count '\n'
                            Position.mkPos line (i - lineEnd - 1)

                report "CG021" operator t.Range.End [ Source range ] "downcast"
            | SynExpr.InferredDowncast(expr = inner; range = range) ->
                expr inner

                let keywordEnd =
                    Position.mkPos range.Start.Line (range.Start.Column + "downcast".Length)

                report "CG021" range.Start keywordEnd [ Source range ] "downcast"
            | SynExpr.Match(expr = matched; clauses = items)
            | SynExpr.MatchBang(expr = matched; clauses = items) ->
                expr matched
                clauses items
                matchRule [ Literal "match"; Source matched.Range ] items
            | SynExpr.MatchLambda(isExnMatch = isHandler; matchClauses = items) ->
                clauses items

                match items with
                | SynMatchClause(pat = first) :: _ when not isHandler ->
                    matchRule [ Literal "function"; Source first.Range ] items
                | _ -> ()
            | SynExpr.Lambda(args = SynSimplePats.SimplePats(pats = args); body = body; parsedData = parsed) ->
                // The parsed data is the code as written; the other fields are derived from it.
                match parsed with
                | Some(pats, body) ->
                    List.iter pat pats
                    expr body
                | None ->
                    args |> List.iter (SimplePat >> push)
                    expr body
            | SynExpr.Typed(expr = inner; targetType = t)
            | SynExpr.TypeTest(expr = inner; targetType = t)
            | SynExpr.Upcast(expr = inner; targetType = t) ->
                expr inner
                typ t
            | SynExpr.New(targetType = t; expr = argument) ->
                createdType t
                expr argument
            | SynExpr.ObjExpr(
                objType = t; argOptions = argument; bindings = bindings; members = members; extraImpls = impls) ->
                createdType t
                argument |> Option.iter (fst >> expr)
                List.iter binding bindings
                members |> List.iter (Member >> push)
                List.iter interfaceImpl impls
            | SynExpr.AnonRecd(copyInfo = copied; recordFields = fields) ->
                copied |> Option.iter (fst >> expr)

                for item in fields do
                    match item with
                    | SynExprAnonRecordFieldOrSpread.Field(field = SynExprAnonRecordField(expr = e)) -> expr e
                    | SynExprAnonRecordFieldOrSpread.Spread(spread = s) -> spread s
            | SynExpr.Record(baseInfo = inherited; copyInfo = copied; recordFields = fields) ->
                inherited
                |> Option.iter (fun (t, argument, _, _, _) ->
                    typ t
                    expr argument)

                copied |> Option.iter (fst >> expr)

                for item in fields do
                    match item with
                    | SynExprRecordFieldOrSpread.Field(field = SynExprRecordField(expr = e)) -> exprOption e
                    | SynExprRecordFieldOrSpread.Spread(spread = s) -> spread s
            | SynExpr.LetOrUse value ->
                List.iter binding value.Bindings
                expr value.Body
            | SynExpr.ForEach(pat = p; enumExpr = source; bodyExpr = body) ->
                pat p
                expr source
                expr body
            | SynExpr.TryWith(tryExpr = body; withCases = items) ->
                expr body
                clauses items
            | SynExpr.TraitCall(supportTys = t; traitSig = m; argExpr = argument) ->
                typ t
                push (MemberSig m)
                expr argument
            | SynExpr.InterpolatedString(contents = parts) ->
                for part in parts do
                    match part with
                    | SynInterpolatedStringPart.String _ -> ()
                    | SynInterpolatedStringPart.FillExpr(fillExpr = e; formatting = formatting) ->
                        expr e

                        match formatting with
                        | SynInterpolationFormatting.DotNet(alignment = alignment) -> exprOption alignment
                        | SynInterpolationFormatting.Printf _ -> ()
            | SynExpr.LibraryOnlyILAssembly(typeArgs = ts; args = arguments; retTy = returned) ->
                types ts
                exprs arguments
                types returned
            | SynExpr.Tuple(exprs = items)
            | SynExpr.ArrayOrList(exprs = items) -> exprs items
            | SynExpr.IndexRange(expr1 = first; expr2 = last) ->
                exprOption first
                exprOption last
            | SynExpr.For(identBody = a; toBody = b; doBody = c)
            | SynExpr.DotIndexedSet(objectExpr = a; indexArgs = b; valueExpr = c)
            | SynExpr.DotNamedIndexedPropertySet(targetExpr = a; argExpr = b; rhsExpr = c)
            | SynExpr.SequentialOrImplicitYield(expr1 = a; expr2 = b; ifNotStmt = c) -> exprs [ a; b; c ]
            | SynExpr.IfThenElse(ifExpr = a; thenExpr = b; elseExpr = c) ->
                exprs [ a; b ]
                exprOption c
            | SynExpr.Quote(operator = a; quotedExpr = b)
            | SynExpr.While(whileExpr = a; doExpr = b)
            | SynExpr.WhileBang(whileExpr = a; doExpr = b)
            | SynExpr.TryFinally(tryExpr = a; finallyExpr = b)
            | SynExpr.Sequential(expr1 = a; expr2 = b)
            | SynExpr.DotSet(targetExpr = a; rhsExpr = b)
            | SynExpr.Set(targetExpr = a; rhsExpr = b)
            | SynExpr.DotIndexedGet(objectExpr = a; indexArgs = b)
            | SynExpr.NamedIndexedPropertySet(expr1 = a; expr2 = b)
            | SynExpr.JoinIn(lhsExpr = a; rhsExpr = b)
            | SynExpr.LibraryOnlyStaticOptimization(expr = a; optimizedExpr = b)
            | SynExpr.LibraryOnlyUnionCaseFieldSet(expr = a; rhsExpr = b)
            | SynExpr.Dynamic(funcExpr = a; argExpr = b) -> exprs [ a; b ]
            | SynExpr.Paren(expr = a)
            | SynExpr.ArrayOrListComputed(expr = a)
            | SynExpr.IndexFromEnd(expr = a)
            | SynExpr.ComputationExpr(expr = a)
            | SynExpr.Do(expr = a)
            | SynExpr.Assert(expr = a)
            | SynExpr.Lazy(expr = a)
            | SynExpr.LongIdentSet(expr = a)
            | SynExpr.DotLambda(expr = a)
            | SynExpr.InferredUpcast(expr = a)
            | SynExpr.AddressOf(expr = a)
            | SynExpr.YieldOrReturn(expr = a)
            | SynExpr.YieldOrReturnFrom(expr = a)
            | SynExpr.DoBang(expr = a)
            | SynExpr.LibraryOnlyUnionCaseFieldGet(expr = a)
            | SynExpr.FromParseError(expr = a)
            | SynExpr.DiscardAfterMissingQualificationAfterDot(expr = a)
            | SynExpr.Fixed(expr = a)
            | SynExpr.DebugPoint(innerExpr = a) -> expr a
            | SynExpr.Const _
            | SynExpr.Typar _
            | SynExpr.Null _
            | SynExpr.ImplicitZero _
            | SynExpr.ArbitraryAfterError _ -> ()
        | Pat p ->
            match p with
            | SynPat.Typed(pat = inner; targetType = t) ->
                pat inner
                typeOf (Source inner.Range) t
            | SynPat.Attrib(pat = inner; attributes = a) ->
                pat inner
                attributes a
            | SynPat.Or(lhsPat = a; rhsPat = b)
            | SynPat.ListCons(lhsPat = a; rhsPat = b)
            | SynPat.As(lhsPat = a; rhsPat = b) ->
                pat a
                pat b
            | SynPat.LongIdent(typarDecls = decls; argPats = arguments) ->
                Option.iter valTypars decls

                match arguments with
                | SynArgPats.Pats pats -> List.iter pat pats
                | SynArgPats.NamePatPairs(pats = pairs) ->
                    for pair in pairs do
                        pat pair.Pattern
            | SynPat.Record(fieldPats = pairs) ->
                for pair in pairs do
                    pat pair.Pattern
            | SynPat.Ands(pats = pats)
            | SynPat.Tuple(elementPats = pats)
            | SynPat.ArrayOrList(elementPats = pats) -> List.iter pat pats
            | SynPat.Paren(pat = inner)
            | SynPat.FromParseError(pat = inner) -> pat inner
            | SynPat.IsInst(pat = t) -> typ t
            | SynPat.QuoteExpr(expr = e) -> expr e
            | SynPat.Const _
            | SynPat.Wild _
            | SynPat.Named _
            | SynPat.Null _
            | SynPat.OptionalVal _
            | SynPat.InstanceMember _ -> ()
        | SimplePat p ->
            match p with
            | SynSimplePat.Typed(pat = inner; targetType = t) ->
                push (SimplePat inner)
                typeOf (Source inner.Range) t
            | SynSimplePat.Attrib(pat = inner; attributes = a) ->
                push (SimplePat inner)
                attributes a
            | SynSimplePat.Id _ -> ()
        | Type(t, context) ->
            let context = Option.defaultValue [ Source t.Range ] context
            let inner t = push (Type(t, Some context))

            match t with
            | SynType.LongIdent name ->
                if isObj name then
                    report "CG024" t.Range.Start t.Range.End context "obj as a type"
            | SynType.App(typeName = name; typeArgs = ts)
            | SynType.LongIdentApp(typeName = name; typeArgs = ts) ->
                inner name
                List.iter inner ts
            | SynType.Tuple(path = segments) ->
                for segment in segments do
                    match segment with
                    | SynTupleTypeSegment.Type t -> inner t
                    | SynTupleTypeSegment.Star _
                    | SynTupleTypeSegment.Slash _ -> ()
            | SynType.AnonRecd(fields = fields) ->
                for _, t in fields do
                    inner t
            | SynType.Fun(argType = a; returnType = b)
            | SynType.StaticConstantNamed(ident = a; value = b)
            | SynType.Or(lhsType = a; rhsType = b) ->
                inner a
                inner b
            | SynType.WithGlobalConstraints(typeName = a; constraints = c) ->
                inner a
                constraints c
            | SynType.SignatureParameter(attributes = a; usedType = t) ->
                attributes a
                inner t
            | SynType.Array(elementType = a)
            | SynType.HashConstraint(innerType = a)
            | SynType.MeasurePower(baseMeasure = a)
            | SynType.WithNull(innerType = a)
            | SynType.Paren(innerType = a) -> inner a
            | SynType.Intersection(types = ts) -> List.iter inner ts
            | SynType.StaticConstantExpr(expr = e) -> expr e
            | SynType.Var _
            | SynType.Anon _
            | SynType.StaticConstant _
            | SynType.StaticConstantNull _
            | SynType.FromParseError _ -> ()
        | Decl d ->
            match d with
            | SynModuleDecl.NestedModule(moduleInfo = info; decls = decls) ->
                typeInfo info
                decls |> List.iter (Decl >> push)
            | SynModuleDecl.Let(bindings = bindings) -> List.iter binding bindings
            | SynModuleDecl.Expr(expr = e) -> expr e
            | SynModuleDecl.Types(typeDefns = defns) -> defns |> List.iter (TypeDefn >> push)
            | SynModuleDecl.Exception(exnDefn = SynExceptionDefn(exnRepr = repr; members = members)) ->
                exceptionRepr repr
                members |> List.iter (Member >> push)
            | SynModuleDecl.Attributes(attributes = a) -> attributes a
            | SynModuleDecl.NamespaceFragment(SynModuleOrNamespace(decls = decls; attribs = a)) ->
                attributes a
                decls |> List.iter (Decl >> push)
            | SynModuleDecl.Open(target = SynOpenDeclTarget.Type(typeName = t)) -> typ t
            | SynModuleDecl.Open _
            | SynModuleDecl.ModuleAbbrev _
            | SynModuleDecl.HashDirective _ -> ()
        | SigDecl d ->
            match d with
            | SynModuleSigDecl.NestedModule(moduleInfo = info; moduleDecls = decls) ->
                typeInfo info
                decls |> List.iter (SigDecl >> push)
            | SynModuleSigDecl.Val(valSig = value) -> valSig value
            | SynModuleSigDecl.Types(types = defns) -> defns |> List.iter (TypeSig >> push)
            | SynModuleSigDecl.Exception(exnSig = SynExceptionSig(exnRepr = repr; members = members)) ->
                exceptionRepr repr
                members |> List.iter (MemberSig >> push)
            | SynModuleSigDecl.NamespaceFragment(SynModuleOrNamespaceSig(decls = decls; attribs = a)) ->
                attributes a
                decls |> List.iter (SigDecl >> push)
            | SynModuleSigDecl.Open(target = SynOpenDeclTarget.Type(typeName = t)) -> typ t
            | SynModuleSigDecl.Open _
            | SynModuleSigDecl.ModuleAbbrev _
            | SynModuleSigDecl.HashDirective _ -> ()
        | TypeDefn(SynTypeDefn(typeInfo = info; typeRepr = repr; members = members; implicitConstructor = ctor)) ->
            typeInfo info
            members |> List.iter (Member >> push)
            ctor |> Option.iter (Member >> push)

            match repr with
            // The signature of a delegate is also there as a member.
            | SynTypeDefnRepr.ObjectModel(members = members) -> members |> List.iter (Member >> push)
            | SynTypeDefnRepr.Simple(simpleRepr = repr) -> simpleRepr repr
            | SynTypeDefnRepr.Exception repr -> exceptionRepr repr
        | TypeSig(SynTypeDefnSig(typeInfo = info; typeRepr = repr; members = members)) ->
            typeInfo info
            members |> List.iter (MemberSig >> push)

            match repr with
            | SynTypeDefnSigRepr.ObjectModel(memberSigs = members) -> members |> List.iter (MemberSig >> push)
            | SynTypeDefnSigRepr.Simple(repr = repr) -> simpleRepr repr
            | SynTypeDefnSigRepr.Exception repr -> exceptionRepr repr
        | Member m ->
            match m with
            | SynMemberDefn.Member(memberDefn = b) -> binding b
            | SynMemberDefn.GetSetMember(memberDefnForGet = getter; memberDefnForSet = setter) ->
                Option.iter binding getter
                Option.iter binding setter
            | SynMemberDefn.ImplicitCtor(attributes = a; ctorArgs = p) ->
                attributes a
                pat p
            | SynMemberDefn.ImplicitInherit(inheritType = t; inheritArgs = e) ->
                typ t
                expr e
            | SynMemberDefn.LetBindings(bindings = bindings) -> List.iter binding bindings
            | SynMemberDefn.AbstractSlot(slotSig = slot) -> valSig slot
            | SynMemberDefn.Interface(interfaceType = t; members = members) ->
                typ t
                members |> Option.iter (List.iter (Member >> push))
            | SynMemberDefn.Inherit(baseType = t) -> Option.iter typ t
            | SynMemberDefn.ValField(fieldInfo = f) -> field f
            | SynMemberDefn.NestedType(typeDefn = t) -> push (TypeDefn t)
            | SynMemberDefn.AutoProperty(attributes = a; ident = ident; typeOpt = t; synExpr = e) ->
                attributes a
                t |> Option.iter (typeOf (Source ident.idRange))
                expr e
            | SynMemberDefn.Open(target = SynOpenDeclTarget.Type(typeName = t)) -> typ t
            | SynMemberDefn.Open _ -> ()
        | MemberSig m ->
            match m with
            | SynMemberSig.Member(memberSig = value) -> valSig value
            | SynMemberSig.Interface(interfaceType = t)
            | SynMemberSig.Inherit(inheritedType = t) -> typ t
            | SynMemberSig.ValField(field = f) -> field f
            | SynMemberSig.NestedType(nestedType = t) -> push (TypeSig t)

    /// The symbol inside a declaration.
    let symbolOf (scope: string) (node: Node) =
        let info (SynComponentInfo(longId = name)) = nested scope (dotted name)

        let bindings items =
            match items with
            | [ SynBinding(headPat = head) ] -> nested scope (declaredName head)
            | _ -> scope

        let exceptionName (SynExceptionDefnRepr(caseName = SynUnionCase(ident = SynIdent(ident, _)))) =
            nested scope ident.idText

        let valueName (SynValSig(ident = SynIdent(ident, _))) = nested scope ident.idText

        match node with
        | Decl(SynModuleDecl.NestedModule(moduleInfo = i))
        | SigDecl(SynModuleSigDecl.NestedModule(moduleInfo = i))
        | TypeDefn(SynTypeDefn(typeInfo = i))
        | TypeSig(SynTypeDefnSig(typeInfo = i)) -> info i
        | Decl(SynModuleDecl.Let(bindings = items))
        | Member(SynMemberDefn.LetBindings(bindings = items)) -> bindings items
        | Member(SynMemberDefn.Member(memberDefn = b)) -> bindings [ b ]
        | Member(SynMemberDefn.GetSetMember(memberDefnForGet = getter; memberDefnForSet = setter)) ->
            bindings (Option.toList (Option.orElse setter getter))
        | Member(SynMemberDefn.AutoProperty(ident = ident)) -> nested scope ident.idText
        | Member(SynMemberDefn.AbstractSlot(slotSig = value))
        | MemberSig(SynMemberSig.Member(memberSig = value))
        | SigDecl(SynModuleSigDecl.Val(valSig = value)) -> valueName value
        | Decl(SynModuleDecl.Exception(exnDefn = SynExceptionDefn(exnRepr = repr)))
        | SigDecl(SynModuleSigDecl.Exception(exnSig = SynExceptionSig(exnRepr = repr))) -> exceptionName repr
        | _ -> scope

    while pending.Count > 0 do
        cancellation.ThrowIfCancellationRequested()
        let struct (context, node) = pending.Pop()

        match node with
        // Each binding of `let rec … and …` has its own name.
        | Decl(SynModuleDecl.Let(isRecursive = r; bindings = (_ :: _ :: _ as items); range = range; trivia = trivia)) ->
            for b in items do
                pending.Push(struct (context, Decl(SynModuleDecl.Let(r, [ b ], range, trivia))))
        | Member(SynMemberDefn.LetBindings((_ :: _ :: _ as items), isStatic, isRecursive, range, trivia)) ->
            for b in items do
                pending.Push(
                    struct (context, Member(SynMemberDefn.LetBindings([ b ], isStatic, isRecursive, range, trivia)))
                )
        | _ ->
            let context =
                { context with
                    Scope = symbolOf context.Scope node
                }

            visit (finder.Enter(context, node)) node

    {
        Found = found
        Tests = finder.Tests
        Marks = finder.Marks
    }

// ---- Parsing ----

/// The top-level declarations with their module or namespace, and the directives and comments.
let private contents (tree: ParsedInput) : (string * Node) list * ParsedInputTrivia =
    let scope (kind: SynModuleOrNamespaceKind) (name: Ident list) =
        match kind with
        // The name comes from the file name.
        | SynModuleOrNamespaceKind.AnonModule
        | SynModuleOrNamespaceKind.GlobalNamespace -> ""
        | SynModuleOrNamespaceKind.NamedModule
        | SynModuleOrNamespaceKind.DeclaredNamespace -> nested "" (dotted name)

    match tree with
    | ParsedInput.ImplFile(ParsedImplFileInput(contents = modules; trivia = trivia)) ->
        [
            for m in modules do
                let (SynModuleOrNamespace(longId = name; kind = kind)) = m
                scope kind name, Decl(SynModuleDecl.NamespaceFragment m)
        ],
        trivia
    | ParsedInput.SigFile(ParsedSigFileInput(contents = modules; trivia = trivia)) ->
        [
            for m in modules do
                let (SynModuleOrNamespaceSig(longId = name; kind = kind)) = m
                scope kind name, SigDecl(SynModuleSigDecl.NamespaceFragment m)
        ],
        trivia

/// Every module and type abbreviation in the file, wherever it is in scope, with what it stands for.
let private abbreviations (roots: (string * Node) list) : Map<string, string> * Map<string, string> =
    let mutable modules = Map.empty
    let mutable types = Map.empty
    let pending = Stack<SynModuleDecl>()

    for _, node in roots do
        match node with
        | Decl d -> pending.Push d
        | _ -> ()

    /// The end of a long name is what counts.
    let target (idents: Ident list) =
        idents |> List.skip (max 0 (idents.Length - 4)) |> dotted |> prefix maxSnippet

    while pending.Count > 0 do
        match pending.Pop() with
        | SynModuleDecl.ModuleAbbrev(ident = ident; longId = idents) ->
            modules <- Map.add ident.idText (target idents) modules
        | SynModuleDecl.Types(typeDefns = definitions) ->
            for SynTypeDefn(typeInfo = SynComponentInfo(longId = name); typeRepr = repr) in definitions do
                match repr with
                | SynTypeDefnRepr.Simple(
                    simpleRepr = SynTypeDefnSimpleRepr.TypeAbbrev(rhsType = SynType.LongIdent(SynLongIdent(id = idents)))) ->
                    types <- Map.add (dotted name) (target idents) types
                | _ -> ()
        | SynModuleDecl.NestedModule(decls = decls)
        | SynModuleDecl.NamespaceFragment(SynModuleOrNamespace(decls = decls)) -> List.iter pending.Push decls
        | _ -> ()

    modules, types

/// Converts a syntax tree to occurrences.
let private scanTree
    (cancellation: CancellationToken)
    (options: ScanOptions)
    (collector: TestCollector)
    (path: string)
    (text: string)
    (tree: ParsedInput)
    : Occurrence list =
    let starts = lineStarts text

    let offset (p: pos) =
        if p.Line < 1 then 0
        elif p.Line > starts.Count then text.Length
        else min text.Length (starts[p.Line - 1] + p.Column)

    let slice (startOffset: int) (endOffset: int) =
        text.Substring(startOffset, max 0 (endOffset - startOffset))

    let roots, trivia = contents tree

    let modules, types = abbreviations roots

    let file =
        {
            InTests = options.IsTestFile
            IsAssertion = options.IsAssertion
            Abbreviations = modules
            TypeAbbreviations = types
        }

    let comments =
        [|
            for comment in trivia.CodeComments do
                match comment with
                | CommentTrivia.LineComment range
                | CommentTrivia.BlockComment range -> struct (offset range.Start, offset range.End)
        |]
        |> Array.sort

    let isWord (c: char) = Char.IsLetterOrDigit c || c = '_'

    /// Appends source text without comments, and with white space only where it separates words.
    let append (sb: StringBuilder) (range: range) =
        let last = offset range.End
        let mutable i = offset range.Start

        let mutable next =
            firstIndex comments.Length (fun k -> let struct (_, e) = comments[k] in e <= i)

        let mutable isSeparated = true
        // Bounds the time for long runs of white space or comments, which add nothing.
        let mutable steps = 0

        while i < last && sb.Length <= maxSnippet && steps < 8 * maxSnippet do
            steps <- steps + 1

            if next < comments.Length && (let struct (s, _) = comments[next] in s <= i) then
                let struct (_, commentEnd) = comments[next]
                i <- max i commentEnd
                next <- next + 1
                isSeparated <- true
            else
                let c = text[i]

                if Char.IsWhiteSpace c then
                    isSeparated <- true
                else
                    if isSeparated && sb.Length > 0 && isWord c && isWord sb[sb.Length - 1] then
                        sb.Append ' ' |> ignore

                    sb.Append c |> ignore
                    isSeparated <- false

                i <- i + 1

    let snippet (parts: Part list) =
        let sb = StringBuilder()

        for part in parts do
            match part with
            | Literal s ->
                if s <> "" && sb.Length > 0 && isWord s[0] && isWord sb[sb.Length - 1] then
                    sb.Append ' ' |> ignore

                sb.Append s |> ignore
            | Source range -> append sb range

        truncate maxSnippet (sb.ToString())

    /// A hash of source text without comments and white space.
    let body (range: range) =
        let hash = BodyHash()
        let last = offset range.End
        let mutable i = offset range.Start

        let mutable next =
            firstIndex comments.Length (fun k -> let struct (_, e) = comments[k] in e <= i)

        while i < last do
            let commentStart =
                if next < comments.Length then
                    let struct (s, _) = comments[next] in s
                else
                    last

            if commentStart <= i then
                let struct (_, commentEnd) = comments[next]
                i <- max i commentEnd
                next <- next + 1
            elif Char.IsWhiteSpace text[i] then
                i <- i + 1
            else
                let start = i

                while i < min last commentStart && not (Char.IsWhiteSpace text[i]) do
                    i <- i + 1

                hash.Add(text.AsSpan(start, i - start))
                hash.Add(" ".AsSpan())

        hash.Finish()

    /// The source text of the parts as written, shortened.
    let excerpt (parts: Part list) =
        parts
        |> List.truncate 8
        |> List.map (fun part ->
            match part with
            | Literal s -> s
            | Source range ->
                let start = offset range.Start

                slice start (min (offset range.End) (start + 4 * maxExcerpt + 1))
                |> prefix (4 * maxExcerpt))
        |> String.concat " "
        |> AgentGates.Core.Text.normalizeWhitespace
        |> truncate maxExcerpt

    let intern = interner ()

    let suppression start last (what: string) =
        let snippet = intern (prefix maxSnippet what)

        {
            RuleId = "CG001"
            Location = locate path starts start last
            Snippet = snippet
            EnclosingSymbol = ""
            CountOnly = false
            Message = intern ("new suppression: " + truncate maxExcerpt snippet)
        }

    let directives =
        [
            for directive in trivia.WarnDirectives do
                match directive with
                | WarnDirectiveTrivia.Warnon _ -> ()
                | WarnDirectiveTrivia.Nowarn range ->
                    let start, last = offset range.Start, offset range.End

                    // One occurrence per code, so that editing a list reports only the added codes.
                    for code in nowarnCodes (slice start last) do
                        suppression start last ("#nowarn " + code)
        ]

    // Comments that silence analyzers, with the place where they start.
    let ignoring =
        let lines = lazy (linesOfSdk text)
        let found = List<Occurrence>()
        let regions = Stack<Occurrence list>()

        for comment in trivia.CodeComments do
            match comment with
            | CommentTrivia.BlockComment _ -> ()
            | CommentTrivia.LineComment range ->
                let report = List.map (suppression (offset range.Start) (offset range.End))

                match Array.tryItem (range.StartLine - 1) lines.Value |> Option.bind ignoringOf with
                | None -> ()
                | Some(Codes codes) -> found.AddRange(report codes)
                | Some(RegionStart codes) -> regions.Push(report codes)
                | Some RegionEnd ->
                    match regions.TryPop() with
                    | true, region -> found.AddRange region
                    | false, _ -> ()

        List.ofSeq found

    let contents = walk cancellation file roots (fun a b -> slice (offset a) (offset b))

    // One for each mark, however many tests it is on.
    let markers = Dictionary<Mark, Occurrence>(HashIdentity.Reference)

    for mark in contents.Marks do
        let location = locate path starts (offset mark.Span.Start) (offset mark.Span.End)
        let marker = if mark.IsFocus then focusMarker else skipMarker
        markers[mark] <- marker location mark.Owner mark.Symbol (excerpt [ Source mark.Span ])

    // A computed name alone is too little to take a call for a test of Expecto.
    if not options.IsTestFile && contents.Tests.Exists(fun t -> t.Name <> "*") then
        collector.AddUnchecked()

    let tests: TestInfo list =
        [
            for t in contents.Tests do
                cancellation.ThrowIfCancellationRequested()

                {
                    Identity = t.Identity
                    Name = t.Name
                    Location = locate path starts (offset t.Anchor.Start) (offset t.Anchor.End)
                    AssertionCount = t.Assertions.Count
                    MaxAssertionCount = t.Assertions.Count
                    Skipped = t.Skip |> Option.map (fun mark -> markers[mark])
                    IsAlwaysSkipped = t.Skip.IsSome
                    Focused = t.Focus |> Option.map (fun mark -> markers[mark])
                    Condition = ""
                    Body = body t.Body
                    Home = if options.IsInProject then InProject else NoProject
                    Project = ""
                }
        ]

    collector.Add(tests, (if options.IsTestFile then List.ofSeq markers.Values else []))
    collector.AddComments comments

    let occurrences =
        [
            for f in contents.Found do
                cancellation.ThrowIfCancellationRequested()

                {
                    RuleId = f.RuleId
                    Location = locate path starts (offset f.Start) (offset f.End)
                    Snippet = intern (snippet f.Parts)
                    EnclosingSymbol = f.Symbol
                    CountOnly = f.CountOnly
                    Message = intern (f.Title + ": " + excerpt f.Parts)
                }
        ]

    merge (directives @ ignoring) occurrences

/// One checker serves all scans: it holds no state that matters for parsing without a cache.
let private checker = lazy (FSharpChecker.Create())

/// Parses and scans a file once; None when it has a syntax error.
let private scanOnce
    (cancellation: CancellationToken)
    (scanOptions: ScanOptions)
    (collector: TestCollector)
    (path: string)
    (text: string)
    (symbols: Set<string>)
    : (Occurrence list * ConditionalDirectiveTrivia list) option =
    let options =
        { FSharpParsingOptions.Default with
            SourceFiles = [| path |]
            ConditionalDefines = Set.toList symbols
            LangVersionText = "preview"
            IsInteractive = path.EndsWith(".fsx", StringComparison.OrdinalIgnoreCase)
            // Allows a file without a module declaration.
            IsExe = true
        }

    // Starts on this thread: a thread of the pool would have a small stack.
    let parsing =
        checker.Value.ParseFile(path, SourceText.ofString text, options, cache = false)
        |> Async.StartImmediateAsTask

    let result = parsing.GetAwaiter().GetResult()

    if result.ParseHadErrors then
        None
    else
        let _, trivia = contents result.ParseTree
        Some(scanTree cancellation scanOptions collector path text result.ParseTree, trivia.ConditionalDirectives)

// ---- Conditional compilation ----

/// A directive in the form that the search for combinations works on.
let private toSeen (directive: ConditionalDirectiveTrivia) : Conditional.Seen =
    /// `!` is handled without recursion: a condition can consist of a million of them.
    let rec convert isNegated condition =
        let result value =
            if isNegated then Conditional.Not value else value

        match condition with
        | IfDirectiveExpression.Not a -> convert (not isNegated) a
        | IfDirectiveExpression.And(a, b) -> result (Conditional.And(convert false a, convert false b))
        | IfDirectiveExpression.Or(a, b) -> result (Conditional.Or(convert false a, convert false b))
        | IfDirectiveExpression.Ident name -> result (Conditional.Symbol name)

    let directive, range =
        match directive with
        | ConditionalDirectiveTrivia.If(condition, range) -> Conditional.If(convert false condition), range
        | ConditionalDirectiveTrivia.Elif(condition, range) -> Conditional.Elif(convert false condition), range
        | ConditionalDirectiveTrivia.Else range -> Conditional.Else, range
        | ConditionalDirectiveTrivia.EndIf range -> Conditional.EndIf, range

    {
        Position = range.StartLine
        Directive = directive
        IsTaken = None
    }

/// Symbols that FCS defines by itself, depending on the file name. `EDITING` is never defined by the
/// compiler, and there is no way to leave it undefined.
let private implicitSymbols =
    RegularExpressions.Regex(
        @"(?<![\w'])(COMPILED|INTERACTIVE|EDITING)(?![\w'])",
        RegularExpressions.RegexOptions.CultureInvariant
    )

/// Renames the implicit symbols on lines that look like directives, so that only this scanner
/// decides what is defined. Returns the suffix too. Lines keep their numbers. FCS only accepts a
/// directive after '\n' and white space; after a lone '\r' or U+2028 it is a syntax error.
let private renameImplicitSymbols (text: string) : string * string =
    // Short, because it is added to every use, and usually the same in both versions of a file. A
    // text cannot be made to contain its own hash.
    let suffix =
        seq { 0..99 }
        |> Seq.map (fun i -> "_cg" + string i)
        |> Seq.tryFind (fun suffix -> not (text.Contains suffix))
        |> Option.defaultWith (fun () ->
            let hash = Security.Cryptography.SHA256.HashData(Encoding.Unicode.GetBytes text)
            "_cg" + Convert.ToHexString(hash).Substring(0, 32))

    let isCondition (line: string) =
        let line = line.AsSpan().TrimStart()
        line.StartsWith "#if" || line.StartsWith "#elif"

    let lines =
        text.Split '\n'
        |> Array.map (fun line ->
            if isCondition line then
                implicitSymbols.Replace(line, "$1" + suffix)
            else
                line)

    String.Join('\n', lines), suffix

/// Scans a file on the current thread, which needs a large stack. `report` gets the occurrences.
let internal scanTextWith
    (scanOptions: ScanOptions)
    (path: string)
    (text: string)
    (cancellation: CancellationToken)
    (report: Occurrence list -> unit)
    : FileScan =
    let text, suffix = renameImplicitSymbols text

    // Defined when the file is used as its extension says. A script can also be compiled in a
    // project, and a source file can be loaded into F# Interactive.
    let usual =
        if path.EndsWith(".fsx", StringComparison.OrdinalIgnoreCase) then
            "INTERACTIVE" + suffix
        else
            "COMPILED" + suffix

    let collector = TestCollector()
    let directives = ref []

    let parse symbols =
        match scanOnce cancellation scanOptions collector path text symbols with
        | Some(occurrences, found) ->
            let seen = List.map toSeen found

            if directives.Value.IsEmpty then
                directives.Value <- seen

            Ok(occurrences, seen)
        // Which branches the compiler sees depends on the project, so it may well accept the file.
        | None when text.Contains "#if" ->
            Error(skipped "code could not be parsed with every side of #if; not scanned completely")
        | None ->
            Error
                { emptyScan with
                    Invalid = Some "could not parse, skipped: syntax error"
                }

    let scan = Conditional.scanAll cancellation report (Set.singleton usual) parse

    // Only needed when a test is behind `#if`.
    let conditionAt = lazy (Conditional.conditionAt directives.Value)

    let tests =
        collector.Tests(fun l -> (conditionAt.Value l.StartLine).Replace(suffix, ""))

    { scan with
        Tests = if scanOptions.IsTestFile then tests else []
        Markers = collector.Markers
        HasUncheckedTests = collector.HasUnchecked
        UncheckedTests = if scanOptions.IsTestFile then [] else tests
        Comments = Comments.read "(*" "*)" text (lineStarts text) collector.Comments
    }

/// `scanTextWith` the default settings.
let internal scanText (path: string) = scanTextWith (defaultOptions path) path

/// The scanner for a file with these options.
let internal limitedFor (options: ScanOptions) : LimitedScanner =
    limitedTo parseTimeout (scanTextWith options)

/// What `scan` uses.
let internal limited = limitedTo parseTimeout scanText

/// Scans an F# source text for CG001, CG002, CG020–CG025 and tests, with the default settings. Text with
/// `#if` is scanned once for every combination of branches that the compiler can see.
let scan: Scanner = limited.Scan
