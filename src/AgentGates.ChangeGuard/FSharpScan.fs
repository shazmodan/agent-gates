/// Pure F# scanner: source text to occurrences. Untyped syntax tree only: no type checking.
/// Input may be hostile, so the tree is walked once with an explicit stack and no step per
/// occurrence depends on how deep the tree is.
module AgentGates.ChangeGuard.FSharpScan

open System
open System.Collections.Generic
open System.Text
open FSharp.Compiler.CodeAnalysis
open FSharp.Compiler.Syntax
open FSharp.Compiler.SyntaxTrivia
open FSharp.Compiler.Text
open AgentGates.ChangeGuard.Model
open AgentGates.ChangeGuard.Scanning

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

/// Whether a file belongs to a test project, where throwing exceptions is fine.
let private isInTestProject (path: string) =
    let is (a: string) b =
        a.Equals(b, StringComparison.OrdinalIgnoreCase)

    let endsWith (suffix: string) (a: string) =
        a.EndsWith(suffix, StringComparison.OrdinalIgnoreCase)

    let segments = path.Split '/'
    let directories = Array.take (segments.Length - 1) segments

    (directories.Length > 0 && is directories[0] "tests")
    || directories |> Array.exists (fun d -> endsWith ".Tests" d || endsWith ".Test" d)

// ---- Rules ----

let private throwing =
    set [ "failwith"; "failwithf"; "invalidOp"; "invalidArg"; "nullArg"; "raise" ]

/// What a walk needs to know about the file.
type private FileInfo =
    {
        InTests: bool
        /// Names declared with `module O = …`, which may stand for a module of FSharp.Core.
        Abbreviations: Set<string>
    }

/// The rule and message title for using a function of FSharp.Core.
let private functionRule (file: FileInfo) (qualifier: string, name: string) : (string * string) option =
    let isIn coreModule =
        qualifier = ""
        || qualifier = coreModule
        || file.Abbreviations.Contains qualifier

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

// ---- Walking ----

/// Walks the declarations once. The occurrences are in no particular order, and syntax that the
/// parser puts in the tree twice is reported twice.
let private walk (file: FileInfo) (roots: (string * Node) list) (textBetween: pos -> pos -> string) : List<Found> =
    let found = List<Found>()
    let pending = Stack<struct (string * Node)>()

    for scope, node in roots do
        pending.Push(struct (scope, node))

    /// Handles one node: reports what it is and pushes what it contains.
    let visit (scope: string) (node: Node) =
        let push node = pending.Push(struct (scope, node))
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
            match nameOf name |> Option.bind (functionRule file) with
            | Some(ruleId, title) -> report ruleId name.Range.Start name.Range.End [ Source whole ] title
            | None -> ()

        match node with
        | Expr e ->
            match e with
            | SynExpr.App(funcExpr = f; argExpr = argument; range = range) ->
                expr argument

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
            | SynExpr.DotGet(expr = a)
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
        let struct (scope, node) = pending.Pop()

        match node with
        // Each binding of `let rec … and …` has its own name.
        | Decl(SynModuleDecl.Let(isRecursive = r; bindings = (_ :: _ :: _ as items); range = range; trivia = trivia)) ->
            for b in items do
                pending.Push(struct (scope, Decl(SynModuleDecl.Let(r, [ b ], range, trivia))))
        | Member(SynMemberDefn.LetBindings((_ :: _ :: _ as items), isStatic, isRecursive, range, trivia)) ->
            for b in items do
                pending.Push(
                    struct (scope, Member(SynMemberDefn.LetBindings([ b ], isStatic, isRecursive, range, trivia)))
                )
        | _ -> visit (symbolOf scope node) node

    found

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

/// Every module abbreviation in the file, wherever it is in scope.
let private abbreviations (roots: (string * Node) list) : Set<string> =
    let mutable found = Set.empty
    let pending = Stack<SynModuleDecl>()

    for _, node in roots do
        match node with
        | Decl d -> pending.Push d
        | _ -> ()

    while pending.Count > 0 do
        match pending.Pop() with
        | SynModuleDecl.ModuleAbbrev(ident = ident) -> found <- Set.add ident.idText found
        | SynModuleDecl.NestedModule(decls = decls)
        | SynModuleDecl.NamespaceFragment(SynModuleOrNamespace(decls = decls)) -> List.iter pending.Push decls
        | _ -> ()

    found

/// Converts a syntax tree to occurrences.
let private scanTree (path: string) (text: string) (tree: ParsedInput) : Occurrence list =
    let starts = lineStarts text

    let offset (p: pos) =
        if p.Line < 1 then 0
        elif p.Line > starts.Count then text.Length
        else min text.Length (starts[p.Line - 1] + p.Column)

    let slice (startOffset: int) (endOffset: int) =
        text.Substring(startOffset, max 0 (endOffset - startOffset))

    let roots, trivia = contents tree

    let file =
        {
            InTests = isInTestProject path
            Abbreviations = abbreviations roots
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

    let directives =
        [
            for directive in trivia.WarnDirectives do
                match directive with
                | WarnDirectiveTrivia.Warnon _ -> ()
                | WarnDirectiveTrivia.Nowarn range ->
                    let start, last = offset range.Start, offset range.End

                    // One occurrence per code, so that editing a list reports only the added codes.
                    for code in nowarnCodes (slice start last) do
                        let snippet = intern ("#nowarn " + prefix maxSnippet code)

                        {
                            RuleId = "CG001"
                            Location = locate path starts start last
                            Snippet = snippet
                            EnclosingSymbol = ""
                            CountOnly = false
                            Message = intern ("new suppression: " + truncate maxExcerpt snippet)
                        }
        ]

    let occurrences =
        [
            for f in walk file roots (fun a b -> slice (offset a) (offset b)) do
                {
                    RuleId = f.RuleId
                    Location = locate path starts (offset f.Start) (offset f.End)
                    Snippet = intern (snippet f.Parts)
                    EnclosingSymbol = f.Symbol
                    CountOnly = f.CountOnly
                    Message = intern $"{f.Title}: {excerpt f.Parts}"
                }
        ]

    merge directives occurrences

/// One checker serves all scans: it holds no state that matters for parsing without a cache.
let private checker = lazy (FSharpChecker.Create())

/// How one parse of a file went.
type private Outcome =
    | Parsed of Occurrence list * ConditionalDirectiveTrivia list
    | Rejected
    | TimedOut

let private scanOnce (limit: TimeSpan) (path: string) (text: string) (symbols: string list) : Outcome =
    let options =
        { FSharpParsingOptions.Default with
            SourceFiles = [| path |]
            ConditionalDefines = symbols
            LangVersionText = "preview"
            IsInteractive = path.EndsWith(".fsx", StringComparison.OrdinalIgnoreCase)
            // Allows a file without a module declaration.
            IsExe = true
        }

    onParserThread limit (fun () ->
        // Starts on this thread: a thread of the pool would have a small stack.
        let parsing =
            checker.Value.ParseFile(path, SourceText.ofString text, options, cache = false)
            |> Async.StartImmediateAsTask

        let result = parsing.GetAwaiter().GetResult()

        if result.ParseHadErrors then
            Rejected
        else
            let _, trivia = contents result.ParseTree
            Parsed(scanTree path text result.ParseTree, trivia.ConditionalDirectives))
    |> Option.defaultValue TimedOut

// ---- Conditional compilation ----

/// Most `#if`, `#elif` and `#else` branches in a file.
let private maxBranches = 1_000

/// Most symbols that can decide about one branch; every combination of them may be tried.
let private maxBranchSymbols = 12

/// Most parses of one file.
let private maxParses = 16

/// What must hold for a branch to be compiled: conditions with their required values.
type private Requirement = (IfDirectiveExpression * bool) list

let rec private isTrue (symbols: Set<string>) (condition: IfDirectiveExpression) : bool =
    match condition with
    | IfDirectiveExpression.And(a, b) -> isTrue symbols a && isTrue symbols b
    | IfDirectiveExpression.Or(a, b) -> isTrue symbols a || isTrue symbols b
    | IfDirectiveExpression.Not a -> not (isTrue symbols a)
    | IfDirectiveExpression.Ident name -> symbols.Contains name

let private symbolsIn (requirement: Requirement) : Set<string> =
    let rec collect found condition =
        match condition with
        | IfDirectiveExpression.And(a, b)
        | IfDirectiveExpression.Or(a, b) -> collect (collect found a) b
        | IfDirectiveExpression.Not a -> collect found a
        | IfDirectiveExpression.Ident name -> Set.add name found

    requirement
    |> List.fold (fun found (condition, _) -> collect found condition) Set.empty

/// Every branch of the directives. The parser lists all of them, also those in inactive code.
let private branches (directives: ConditionalDirectiveTrivia list) : Requirement list =
    /// `around` is what the enclosing branches require, `before` that earlier branches were not taken.
    let rec next directives (groups: struct (Requirement * Requirement) list) found =
        match directives, groups with
        | ConditionalDirectiveTrivia.If(condition, _) :: rest, _ ->
            let around =
                match groups with
                | struct (_, current) :: _ -> current
                | [] -> []

            let branch = (condition, true) :: around
            // Until the next #elif or #else, the last element of the pair is the current branch.
            next rest (struct ((condition, false) :: around, branch) :: groups) (branch :: found)
        | ConditionalDirectiveTrivia.Elif(condition, _) :: rest, struct (before, _) :: outer ->
            let branch = (condition, true) :: before
            next rest (struct ((condition, false) :: before, branch) :: outer) (branch :: found)
        | ConditionalDirectiveTrivia.Else _ :: rest, struct (before, _) :: outer ->
            next rest (struct (before, before) :: outer) (before :: found)
        | ConditionalDirectiveTrivia.EndIf _ :: rest, _ :: outer -> next rest outer found
        // Unbalanced directives are a syntax error.
        | _ :: rest, [] -> next rest [] found
        | [], _ -> List.rev found

    next directives [] []

/// Which symbols to define in each parse, so that every branch that can be compiled is seen in at
/// least one; None when that takes too much. `usual` is only left undefined for branches that need it.
let private configurations (usual: string) (directives: ConditionalDirectiveTrivia list) : Set<string> list option =
    let all = branches directives
    let plain = Set.singleton usual

    let isSeen (configuration: Set<string>) (requirement: Requirement) =
        requirement
        |> List.forall (fun (condition, value) -> isTrue configuration condition = value)

    /// Adds a configuration for each branch that none reaches yet.
    let rec cover chosen remaining =
        match remaining with
        | _ when List.length chosen > maxParses -> None
        | [] -> Some(List.rev chosen)
        | requirement :: rest when chosen |> List.exists (fun c -> isSeen c requirement) -> cover chosen rest
        | requirement :: rest ->
            let symbols = Set.remove usual (symbolsIn requirement) |> Set.toArray

            if symbols.Length > maxBranchSymbols then
                None
            else
                Seq.allPairs [ plain; Set.empty ] (seq { 0 .. (1 <<< symbols.Length) - 1 })
                |> Seq.map (fun (start, bits) ->
                    symbols
                    |> Seq.indexed
                    |> Seq.filter (fun (i, _) -> bits &&& (1 <<< i) <> 0)
                    |> Seq.fold (fun defined (_, symbol) -> Set.add symbol defined) start)
                |> Seq.tryFind (fun configuration -> isSeen configuration requirement)
                |> function
                    | Some configuration -> cover (configuration :: chosen) rest
                    // No project can compile this branch.
                    | None -> cover chosen rest

    if all.IsEmpty then
        Some [ plain ]
    elif all.Length > maxBranches then
        None
    else
        let everything = all |> Seq.map symbolsIn |> Set.unionMany |> Set.add usual
        // With everything defined, one more parse usually covers the rest.
        cover (List.distinct [ everything; plain ]) all

/// The lines of the directives the parser saw.
let private linesOf (directives: ConditionalDirectiveTrivia list) : int list =
    directives
    |> List.map (function
        | ConditionalDirectiveTrivia.If(_, range)
        | ConditionalDirectiveTrivia.Elif(_, range)
        | ConditionalDirectiveTrivia.Else range
        | ConditionalDirectiveTrivia.EndIf range -> range.StartLine)

/// The lines that look like directives, also inside strings and comments.
let private directiveLines (text: string) : int list =
    text.Split '\n'
    |> Seq.indexed
    |> Seq.filter (fun (_, line) ->
        let line = line.AsSpan().TrimStart()

        line.StartsWith "#if"
        || line.StartsWith "#elif"
        || line.StartsWith "#else"
        || line.StartsWith "#endif")
    |> Seq.map (fun (i, _) -> i + 1)
    |> List.ofSeq

/// Symbols that FCS defines by itself, depending on the file name. `EDITING` is never defined by the
/// compiler, and there is no way to leave it undefined.
let private implicitSymbols =
    RegularExpressions.Regex(
        @"(?<![\w'])(COMPILED|INTERACTIVE|EDITING)(?![\w'])",
        RegularExpressions.RegexOptions.CultureInvariant
    )

/// Renames the implicit symbols on lines that look like directives, so that only this scanner
/// decides what is defined. Returns the suffix too. Lines keep their numbers.
let private renameImplicitSymbols (text: string) : string * string =
    // Short, because it is added to every use, and usually the same in both versions of a file. A
    // text cannot be made to contain its own hash.
    let suffix =
        seq { 0..99 }
        |> Seq.map (fun i -> $"_cg{i}")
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

/// Scans an F# source text for CG001, CG002 and CG020–CG025. Text with `#if` is scanned several
/// times with different symbols defined, so that every branch is seen.
let scan: Scanner =
    fun path text ->
        let text, suffix = renameImplicitSymbols text

        // Defined when the file is used as its extension says. A script can also be compiled in a
        // project, and a source file can be loaded into F# Interactive.
        let usual =
            if path.EndsWith(".fsx", StringComparison.OrdinalIgnoreCase) then
                "INTERACTIVE" + suffix
            else
                "COMPILED" + suffix

        let watch = Diagnostics.Stopwatch.StartNew()

        /// What is left of the time for this file, for all its parses together.
        let remaining () =
            max TimeSpan.Zero (parseTimeout - watch.Elapsed)

        let skipped occurrences reason timedOut =
            {
                Occurrences = occurrences
                Skipped = Some reason
                Invalid = None
                TimedOut = timedOut
            }

        let tooSlow = "code takes too long to parse; not scanned completely"

        // Which branches the compiler sees depends on the project, so it may well accept the file.
        let brokenBranch =
            "code could not be parsed with every side of #if; not scanned completely"

        // Such a string or comment can start in one branch and hide directives, and with them code,
        // with some symbols only. The branches then say nothing about what has been seen.
        let spanning = "a string or comment contains #if directives; not scanned completely"

        let written = lazy (directiveLines text)

        /// Scans with the remaining configurations, given the occurrences so far.
        let rec scanRest found configurations =
            match configurations with
            | [] -> { emptyScan with Occurrences = found }
            | symbols :: rest ->
                match scanOnce (remaining ()) path text (Set.toList symbols) with
                | TimedOut -> skipped found tooSlow true
                | Rejected -> skipped found brokenBranch false
                | Parsed(_, directives) when linesOf directives <> written.Value -> skipped found spanning false
                | Parsed(more, _) -> scanRest (merge found more) rest

        match scanOnce (remaining ()) path text [ usual ] with
        | TimedOut -> skipped [] tooSlow true
        | Rejected when text.Contains "#if" -> skipped [] brokenBranch false
        | Rejected ->
            { emptyScan with
                Invalid = Some "could not parse, skipped: syntax error"
            }
        // Without directives, text that looks like one is always in a string or comment.
        | Parsed(found, []) -> { emptyScan with Occurrences = found }
        | Parsed(found, directives) when linesOf directives <> written.Value -> skipped found spanning false
        | Parsed(found, directives) ->
            // On the large stack, because conditions can nest deeply.
            match onParserThread (remaining ()) (fun () -> configurations usual directives) with
            | None -> skipped found tooSlow true
            | Some None -> skipped found "too many combinations of #if symbols; not scanned completely" false
            | Some(Some configurations) -> configurations |> List.filter ((<>) (Set.singleton usual)) |> scanRest found
