module AgentGates.ChangeGuard.Tests.FSharpScanTests

open System
open System.Diagnostics
open System.Runtime.InteropServices
open Expecto
open AgentGates.ChangeGuard
open AgentGates.ChangeGuard.Tests.HostileInput
open AgentGates.ChangeGuard.Tests.Preprocessed

let private scanText (source: string) = FSharpScan.scan "src/A.fs" source

/// The occurrences of a rule that are reported, not only counted.
let private scanFor (rule: string) (source: string) =
    (scanText source).Occurrences
    |> List.filter (fun o -> o.RuleId = rule && not o.CountOnly)

/// One test per source: the number of occurrences of a rule.
let private counts (rule: string) (cases: (string * string * int) list) =
    testList
        rule
        [
            for (name, source, expected) in cases do
                testCase name
                <| fun () ->
                    let result = scanText source
                    Expect.isNone result.Skipped "scanned"
                    Expect.isNone result.Invalid "valid"
                    Expect.equal (List.length (scanFor rule source)) expected source
        ]

/// The lines where a rule finds something.
let private linesOf (rule: string) (source: string) : int list =
    scanFor rule source |> List.map (fun o -> o.Location.StartLine)

[<Tests>]
let countTests =
    testList
        "F# scan"
        [
            counts
                "CG001"
                [
                    "quoted code", "#nowarn \"3370\"", 1
                    "one occurrence per code", "#nowarn \"3370\" \"40\" \"FS0025\"", 3
                    "codes without quotes", "#nowarn 40 FS0025", 2
                    "a trailing comment is not a code", "#nowarn \"40\" // because \"25\"", 1
                    "inside a nested module", "module M =\n    #nowarn \"40\"\n    let a = 1", 1
                    "warnon is not a suppression", "#warnon \"40\"", 0
                    "text in a comment or string is ignored", "// #nowarn \"1\"\nlet s = \"\n#nowarn 1\n\"", 0
                    "in an inactive branch", "#if FOO\n#nowarn \"40\"\n#endif", 1
                    "a space after # makes it no directive, also for the compiler", "# nowarn \"40\"", 0
                    // What the SDK of F# analyzers accepts.
                    "an ignored line", "let a = 1 // fsharpanalyzer: ignore-line FCC001", 1
                    "an ignored next line", "// fsharpanalyzer: ignore-line-next FCC001\nlet a = 1", 1
                    "an ignored file", "// fsharpanalyzer: ignore-file FCC001", 1
                    "an ignored region",
                    "// fsharpanalyzer: ignore-region-start FCC001\nlet a = 1\n// fsharpanalyzer: ignore-region-end",
                    1
                    "one occurrence per ignored code", "// fsharpanalyzer: ignore-file FCC001, FCC002,FCC001,", 2
                    "after other text in the comment", "//see #12 fsharpanalyzer: ignore-line FCC001", 1
                    "in a string before a comment, which ignores too",
                    "let a = \"fsharpanalyzer: ignore-line FCC001\" // why",
                    1
                    "in an inactive branch, ignored", "#if FOO\n// fsharpanalyzer: ignore-file FCC001\n#endif", 1
                    // The compiler does not end a line at a lone \r, but the SDK looks lines up in a text that does.
                    "the line that the SDK takes for that of the comment",
                    "let s = \"\r\"\nlet a = \"fsharpanalyzer: ignore-file FCC001,\"\n// why",
                    // The quote is a code for the SDK.
                    2
                    "the same after more of them, in block comments",
                    "(* \rx\r *)\n(* fsharpanalyzer: ignore-file FCC001, *)\nlet b = 1\n// why",
                    2
                    "a region without an end, which ignores nothing", "// fsharpanalyzer: ignore-region-start FCC001", 0
                    "an end without a start", "// fsharpanalyzer: ignore-region-end", 0
                    "regions in each other",
                    lines
                        [
                            "// fsharpanalyzer: ignore-region-start FCC001"
                            "// fsharpanalyzer: ignore-region-start FCC002"
                            "// fsharpanalyzer: ignore-region-end"
                        ],
                    1
                    "an ignore comment that the analyzers do not take",
                    lines
                        [
                            "// fsharpanalyzer: ignore-line"
                            "// fsharpanalyzer:ignore-line FCC001"
                            "// fsharpanalyzer:  ignore-line FCC001"
                            "// FSharpAnalyzer: ignore-line FCC001"
                            "// fsharpanalyzer: ignore-lines FCC001"
                            "(* fsharpanalyzer: ignore-line FCC001 *)"
                            "let a = \"fsharpanalyzer: ignore-line FCC001\""
                            "let b = \"\"\""
                            "// fsharpanalyzer: ignore-line FCC001"
                            "\"\"\""
                        ],
                    0
                ]
            counts
                "CG002"
                [
                    "on a binding", "[<SuppressMessage(\"a\", \"b\")>]\nlet x = 1", 1
                    "on the assembly", "[<assembly: SuppressMessage(\"a\", \"b\")>]\ndo ()", 1
                    "qualified name with suffix",
                    "[<System.Diagnostics.CodeAnalysis.SuppressMessageAttribute(\"a\", \"b\")>]\nlet x = 1",
                    1
                    "on a type, a member, a parameter, a field and a union case",
                    lines
                        [
                            "[<SuppressMessage(\"t\", \"b\")>]"
                            "type C() ="
                            "    [<SuppressMessage(\"m\", \"b\")>]"
                            "    member _.M([<SuppressMessage(\"p\", \"b\")>] x) = x"
                            "type R = { [<SuppressMessage(\"f\", \"b\")>] F: int }"
                            "type U = | [<SuppressMessage(\"u\", \"b\")>] A"
                        ],
                    5
                    "among other attributes", "[<Obsolete; SuppressMessage(\"a\", \"b\")>]\nlet x = 1", 1
                    "another attribute", "[<Obsolete>]\nlet x = 1", 0
                ]
            counts
                "CG020"
                [
                    "with a type", "let x = Unchecked.defaultof<int>", 1
                    "with an inferred type", "let x: int = Unchecked.defaultof<_>", 1
                    "without type arguments", "let x: int = Unchecked.defaultof", 1
                    "fully qualified", "let x = Microsoft.FSharp.Core.Operators.Unchecked.defaultof<int>", 1
                    "Unchecked opened", "let x = defaultof<int>", 1
                    "inside a call", "let x = f (Unchecked.defaultof<int>, 1)", 1
                    "a member of the result", "let x = Unchecked.defaultof<string>.Length", 1
                    "another function of Unchecked", "let x = Unchecked.hash 1", 0
                    "through a module abbreviation",
                    "module U = Microsoft.FSharp.Core.Operators.Unchecked\nlet x = U.defaultof<int>",
                    1
                ]
            counts
                "CG021"
                [
                    "operator", "let f x = x :?> int", 1
                    "keyword", "let f x : int = downcast x", 1
                    "unbox", "let f x : int = unbox x", 1
                    "unbox with a type", "let f x = unbox<int> x", 1
                    "unbox in a pipe", "let f x : int = x |> unbox", 1
                    "qualified unbox", "let f x = Operators.unbox<int> x", 1
                    "a chain", "let f x = (x :?> obj) :?> int", 2
                    "upcast and type test", "let f (x: exn) = x :> System.Object, (x :? ArgumentException)", 0
                    "a member called unbox", "let f (x: Box) = x.unbox", 0
                    "through a module abbreviation in a nested module",
                    "module M =\n    module O = Microsoft.FSharp.Core.Operators\n    let f x : int = O.unbox x",
                    1
                    "the functions behind unbox",
                    "let f x : int = LanguagePrimitives.IntrinsicFunctions.UnboxGeneric x\nlet g x : int = UnboxFast x",
                    2
                ]
            counts
                "CG022"
                [
                    "module level", "let mutable x = 1", 1
                    "local", "let f () =\n    let mutable x = 1\n    x", 1
                    "in a class", "type C() =\n    let mutable x = 1\n    static let mutable y = 1", 2
                    "record field", "type R = { mutable A: int; B: int }", 1
                    "class field", "type C =\n    val mutable x: int\n    val y: int", 1
                    "immutable", "let x = 1\nlet y = ref 1", 0
                ]
            counts
                "CG023"
                [
                    "every function",
                    lines
                        [
                            "let a () = failwith \"a\""
                            "let b () = failwithf \"%d\" 1"
                            "let c () = invalidOp \"c\""
                            "let d () = invalidArg \"d\" \"e\""
                            "let e () = raise (exn \"e\")"
                            "let f () = exn \"e\" |> raise"
                            "let g () = nullArg \"g\""
                        ],
                    7
                    "reraise and other functions", "let a () = try b () with _ -> reraise ()", 0
                    "extern declarations", "[<DllImport(\"x\")>]\nextern int f(int a)", 0
                ]
            counts
                "CG024"
                [
                    "parameter", "let f (x: obj) = 1", 1
                    "return type", "let f x : obj = x", 1
                    "in a generic type", "let x: Map<string, obj> = Map.empty", 1
                    "in a function type", "type F = int -> obj", 1
                    "record field, union case and abstract member",
                    lines
                        [
                            "type R = { A: obj }"
                            "type U = U of obj"
                            "type I ="
                            "    abstract M: obj -> int"
                        ],
                    3
                    "auto property", "type C() =\n    member val P: obj = null with get, set", 1
                    "System.Object", "let f (x: System.Object) = 1", 1
                    "box", "let f x = box x", 1
                    "box in a pipe", "let f x = x |> box", 1
                    "creating an object, for example as a lock", "let x = obj ()\nlet y = new obj()", 0
                    "an object expression", "let x = { new obj() with member _.ToString() = \"\" }", 0
                    "a value called obj", "let f obj = obj", 0
                ]
            counts
                "CG025"
                [
                    "unit", "let f x = match x with | 1 -> () | _ -> ()", 1
                    "failwith", "let f x = match x with | 1 -> 2 | _ -> failwith \"no\"", 1
                    "failwithf with arguments", "let f x = match x with | 1 -> 2 | _ -> failwithf \"%d %d\" x x", 1
                    "defaultof", "let f x = match x with | 1 -> 2 | _ -> Unchecked.defaultof<_>", 1
                    "in parentheses", "let f x = match x with | 1 -> () | (_) -> (())", 1
                    "with a name", "let f x = match x with | 1 -> () | _ as y -> ()", 1
                    "in an or pattern", "let f x = match x with | 1 -> () | 2 | _ -> ()", 1
                    "a tuple of wildcards", "let f x = match x with | 1, 2 -> () | _, _ -> ()", 1
                    "function", "let f = function 1 -> () | _ -> ()", 1
                    "match!", "let f x = async { match! x with | 1 -> () | _ -> () }", 1
                    "a real value", "let f x = match x with | 1 -> 2 | _ -> 3", 0
                    "a guarded wildcard", "let f x = match x with | 1 -> () | _ when x > 2 -> ()", 0
                    "a wildcard inside a pattern", "let f x = match x with | Some _ -> () | None -> ()", 0
                    "an exception handler", "let f x = try x () with _ -> ()", 0
                    "functions of another module with the same name",
                    "let f x = match x with | 1 -> 2 | _ -> Log.failwith x\nlet g x = match x with | 1 -> 2 | _ -> X.defaultof",
                    0
                    "failwith through a module abbreviation",
                    "module O = Operators\nlet f x = match x with | 1 -> 2 | _ -> O.failwith \"no\"",
                    1
                ]
        ]

/// A random file with nested directives and with constructs put together from several branches.
let private randomSource (random: Random) : string =
    let source =
        RandomSource(random, [ "&&"; "||" ], [ "A"; "B"; "C"; "A"; "B"; "C"; "COMPILED"; "INTERACTIVE" ])

    let mutable names = 0

    let simple () =
        names <- names + 1

        source.Pick
            [
                $"let a{names} = unbox 1"
                $"let mutable b{names} = 1"
                $"let c{names} (x: obj) = 1"
            ]

    let split () =
        names <- names + 1

        match source.Next 2 with
        | 0 ->
            [ $"let f{names} x ="; "    match x with"; "    | 1 -> ()"; "    | _ ->" ]
            @ source.Block(1, (fun () -> source.Pick [ "        ()"; "        log ()"; "        // none" ]))
            @ source.Block(1, (fun () -> source.Pick [ "        log ()"; "        // none" ]))
            @ [ "        ()" ]
        | _ ->
            [ $"let g{names} =" ]
            @ source.Block(1, (fun () -> source.Pick [ "    unbox"; "    raise"; "    id" ]))
            @ [ "        (" ]
            @ source.Block(1, (fun () -> source.Pick [ "        exn \"a\""; "        exn \"b\"" ]))
            @ [ "        )" ]

    lines (source.Block(2, simple) @ split () @ source.Block(1, simple) @ split ())

/// Every place an expression can be in: a construct there must be found.
let private expressionPlaces =
    [
        "let x = f (%s)"
        "let x = (%s) + 1"
        "let x = [ %s ]"
        "let x = [| 1; %s |]"
        "let x = (1, %s)"
        "let x = struct (1, %s)"
        "let x = {| A = %s |}"
        "let x = { A = %s }"
        "let x = { y with A = %s }"
        "let x = { (%s) with A = 1 }"
        "let x = new T(%s)"
        "let x = { new T(%s) with member _.M() = 1 }"
        "let x = { new T() with member _.M() = %s }"
        "let x =\n    { new T() with\n        member _.M() = 1\n      interface I with\n        member _.N() = %s }"
        "while %s do ()"
        "while a do (%s)"
        "for i in 1 .. %s do ()"
        "for i = 1 to %s do ()"
        "for i in a do (%s)"
        "let x = fun a -> %s"
        "let x = fun (a, b) (C c) -> %s"
        "let x = function a -> %s"
        "let x = match %s with a -> 1"
        "let x = match a with b when %s -> 1 | _ -> 2"
        "do (%s)"
        "assert (%s)"
        "let x = try %s with _ -> 1"
        "let x = try 1 with _ -> %s"
        "let x = try 1 finally (%s)"
        "let x = lazy (%s)"
        "let x = (a; %s)"
        "let x = if %s then 1 else 2"
        "let x = if a then %s else 2"
        "let x = if a then 1 else %s"
        "a <- %s"
        "a.B <- %s"
        "(f 1).B <- %s"
        "a.[0] <- %s"
        "a.[%s] <- 1"
        "a[%s] <- 1"
        "let x = a.[%s]"
        "let x = a[%s ..]"
        "let x = a[.. ^(%s)]"
        "let x = (%s).Length"
        "let x = (%s) :> int"
        "let x = (%s) :? int"
        "let x = (%s : int)"
        "let x = upcast (%s)"
        "let x = seq { yield %s }"
        "let x = seq { yield! %s }"
        "let x = async { return %s }"
        "let x = async { let! a = %s in return a }"
        "let x = async { use! a = %s in return a }"
        "let x = async { do! %s }"
        "let x = async { while! %s do () }"
        "let x = async { match! %s with a -> () }"
        "let x = (let a = %s in a)"
        "let x = (use a = %s in a)"
        "let x = <@ %s @>"
        "let x = $\"a{%s}b\""
        "let x = a?b(%s)"
        "let x = List.map _.M(%s)"
        "let x = &(%s)"
        "let inline f (a: ^T) = (^T: (member M: int -> int) (a, %s))"
        "[<A(%s)>]\nlet x = 1"
        "module M =\n    let x = %s"
        "type C() =\n    let x = %s"
        "type C() =\n    do (%s)"
        "type C() =\n    inherit B(%s)"
        "type C() =\n    member _.M() = %s"
        "type C() =\n    member _.P with get () = 1 and set v = f (%s)"
        "type C() =\n    member val P = %s with get"
        "type C() =\n    new(a) = C(%s)"
        "type C() =\n    interface I with\n        member _.M() = %s"
        "type R = { A: int } with\n    member _.M() = %s"
        "type E = A = (%s)"
        "exception E of int with\n    member _.M() = %s"
    ]

[<Tests>]
let placeTests =
    testList
        "F# expressions are found everywhere"
        [
            for place in expressionPlaces do
                testCase (place.Replace("\n", "\\n"))
                <| fun () ->
                    let source = place.Replace("%s", "unbox 1")
                    Expect.isNone (scanText source).Invalid "valid"
                    Expect.hasLength (scanFor "CG021" source) 1 source
        ]

[<Tests>]
let typePlaceTests =
    testList
        "F# types are found everywhere"
        [
            for source in
                [
                    "let f (x: obj) = 1"
                    "let f (Some (x: obj)) = 1"
                    "let f = fun (x: obj) -> 1"
                    "let x = (a : obj)"
                    "let x = f<obj> 1"
                    "let x = a :> obj"
                    "let x = a :? obj"
                    "let x = match a with :? obj -> 1"
                    "let x = typeof<obj[]>"
                    "let f (x: 'a when 'a :> obj) = 1"
                    "let x: {| A: obj |} = a"
                    "let x: struct (int * obj) = a"
                    "let f (x: #obj) = 1"
                    "let x: A.B<obj>.C = a"
                    "type T = obj"
                    "type T<'a when 'a :> obj> = A"
                    "type D = delegate of obj -> int"
                    "type C(x: obj) =\n    member _.M() = 1"
                    "type C(x: obj) = class end"
                    "type C() =\n    inherit B<obj>()"
                    "type C() =\n    interface I<obj> with\n        member _.M() = 1"
                    "type C() =\n    static member M(?x: obj) = 1"
                    "type C =\n    val x: obj"
                    "exception E of obj"
                    "for (x: obj) in a do ()"
                    "let x: obj | null = a"
                ] do
                testCase (source.Replace("\n", "\\n"))
                <| fun () ->
                    Expect.isNone (scanText source).Invalid "valid"
                    Expect.hasLength (scanFor "CG024" source) 1 source

            testCase "signature files"
            <| fun () ->
                let source =
                    lines
                        [
                            "module A"
                            "val f: obj -> int"
                            "val mutable x: int"
                            "type R = { mutable A: obj }"
                            "type C ="
                            "    new: unit -> C"
                            "    member M: obj -> int"
                            "module N ="
                            "    [<SuppressMessage(\"a\", \"b\")>]"
                            "    val g: int"
                            "type D = delegate of obj -> int"
                        ]

                let result = FSharpScan.scan "src/A.fsi" source
                Expect.isNone result.Invalid "valid"

                Expect.equal
                    (result.Occurrences |> List.map (fun o -> o.RuleId, o.Location.StartLine))
                    [
                        "CG024", 2
                        "CG022", 3
                        "CG022", 4
                        "CG024", 4
                        "CG024", 7
                        "CG002", 9
                        "CG024", 11
                    ]
                    "occurrences"
        ]

[<Tests>]
let detailTests =
    testList
        "F# scan details"
        [
            testCase "codes are normalized"
            <| fun () ->
                let snippets source =
                    scanFor "CG001" source |> List.map (fun o -> o.Snippet)

                let expected = snippets "#nowarn \"25\""
                Expect.hasLength expected 1 "one"

                for source in [ "#nowarn 25"; "#nowarn FS0025"; "#nowarn   \"FS25\"" ] do
                    Expect.equal (snippets source) expected source

            testCase "of several commands in a line, the one that the SDK takes"
            <| fun () ->
                let snippets source =
                    scanFor "CG001" source |> List.map (fun o -> o.Snippet)

                for source, expected in
                    [
                        "// fsharpanalyzer: ignore-file A,B fsharpanalyzer: ignore-line C",
                        "fsharpanalyzer: ignore-line C"
                        "// fsharpanalyzer: ignore-line A fsharpanalyzer: ignore-line-next B",
                        "fsharpanalyzer: ignore-line-next B"
                        "// fsharpanalyzer: ignore-line A fsharpanalyzer: ignore-file B",
                        "fsharpanalyzer: ignore-line A fsharpanalyzer: ignore-file B"
                    ] do
                    Expect.equal (snippets source) [ expected ] source

            testCase "enclosing symbols: namespace, module, type, member and binding"
            <| fun () ->
                let source =
                    lines
                        [
                            "namespace Auth.Core"
                            "module Session ="
                            "    let validate x = unbox x"
                            "    module Inner ="
                            "        let (|P|_|) x ="
                            "            let local = unbox x"
                            "            local"
                            "type Token() ="
                            "    let cached = unbox 1"
                            "    member this.Read x = unbox x"
                            "    static member Write x = unbox x"
                            "    member _.Size with get () = unbox 1"
                            "    interface System.IDisposable with"
                            "        member _.Dispose() = unbox 1"
                        ]

                Expect.equal
                    (scanFor "CG021" source |> List.map (fun o -> o.EnclosingSymbol))
                    [
                        "Auth.Core.Session.validate"
                        "Auth.Core.Session.Inner.|P|_|"
                        "Auth.Core.Token.cached"
                        "Auth.Core.Token.Read"
                        "Auth.Core.Token.Write"
                        "Auth.Core.Token.Size"
                        "Auth.Core.Token.Dispose"
                    ]
                    "symbols"

            testCase "a file without a module declaration has no module name"
            <| fun () ->
                let o = scanFor "CG021" "let f x = unbox x" |> List.exactlyOne
                Expect.equal o.EnclosingSymbol "f" "binding only"

            testCase "formatting and comments do not change the snippet"
            <| fun () ->
                let snippets rule source =
                    scanFor rule source |> List.map (fun o -> o.Snippet)

                let compact = snippets "CG021" "let f x = unbox<int>(g x, 1)"
                Expect.hasLength compact 1 "one"

                Expect.equal
                    (snippets "CG021" "let f x =\n    unbox<int> (\n        g x, // why\n        (* c *) 1\n    )")
                    compact
                    "same construct"

                let annotation = snippets "CG024" "let f (x:obj) = 1"
                Expect.hasLength annotation 1 "one"
                Expect.equal (snippets "CG024" "let f (x : obj) = 1") annotation "annotation"

            testCase "a type without a name stands alone in the message"
            <| fun () ->
                let o = scanFor "CG024" "type U = U of obj" |> List.exactlyOne
                Expect.equal o.Message "obj as a type: obj" "message"

            testCase "words stay apart in the snippet"
            <| fun () ->
                let snippet source =
                    (scanFor "CG021" source |> List.exactlyOne).Snippet

                Expect.notEqual (snippet "let f = unbox (a b)") (snippet "let f = unbox (ab)") "different code"

            testCase "changing only the justification does not change the snippet"
            <| fun () ->
                let snippet why =
                    let source =
                        "[<SuppressMessage(\"a\", \"b\", Justification = \"" + why + "\")>]\nlet x = 1"

                    (scanFor "CG002" source |> List.exactlyOne).Snippet

                Expect.equal (snippet "x") (snippet "y") "same"

            testCase "exceptions in test projects are not reported"
            <| fun () ->
                let count path =
                    (FSharpScan.scan path "let f () = failwith \"x\"").Occurrences.Length

                for path in [ "tests/A/B.fs"; "src/My.Tests/B.fs"; "src/a/My.Test/c/B.fs" ] do
                    Expect.equal (count path) 0 path

                for path in [ "src/B.fs"; "src/tests.fs"; "src/Contests/B.fs" ] do
                    Expect.equal (count path) 1 path

            testCase "both sides of #if are scanned once each"
            <| fun () ->
                let source =
                    "#if A && (B || !C)\nlet x = unbox 1\n#else\nlet x = unbox 2\n#endif\nlet y = unbox 3"

                let found = scanFor "CG021" source |> List.map (fun o -> o.Location.StartLine)
                Expect.contains found 6 "the unconditional line"
                Expect.equal (List.distinct found) found "once each"

                let simple = source.Replace(" && (B || !C)", "")

                Expect.equal
                    (scanFor "CG021" simple |> List.map (fun o -> o.Location.StartLine))
                    [ 2; 4; 6 ]
                    "both sides"

            testCase "every #if branch that some set of symbols reaches is scanned"
            <| fun () ->
                for (name, source) in
                    [
                        "a mix of defined and undefined", "#if A && !B\nlet x = unbox 1\n#endif"
                        "the other way around", "#if !A && B\nlet x = unbox 1\n#endif"
                        "elif", "#if A\nlet y = 1\n#elif B\nlet x = unbox 1\n#endif"
                        "else after elif", "#if !A\nlet y = 1\n#elif B\nlet y = 2\n#else\nlet x = unbox 1\n#endif"
                        "nested with opposite conditions", "#if A\n#if !B\nlet x = unbox 1\n#endif\n#endif"
                        "with the symbol that is always defined", "#if COMPILED && !A && B\nlet x = unbox 1\n#endif"
                    ] do
                    let result = scanText source
                    Expect.equal (result.Skipped, result.Invalid) (None, None) name
                    Expect.hasLength (scanFor "CG021" source) 1 name

            testCase "branches for the compiler and for F# Interactive are scanned in every file"
            <| fun () ->
                // A script can be compiled in a project, and a source file can be loaded by a script.
                for path in [ "src/A.fs"; "src/A.fsx" ] do
                    for condition in
                        [
                            "COMPILED"
                            "!COMPILED"
                            "INTERACTIVE"
                            "!INTERACTIVE"
                            "A && !COMPILED"
                            // The parser defines this one by itself; the compiler does not.
                            "EDITING"
                            "!EDITING"
                            "!(EDITING)||COMPILED_cg0 && !COMPILED"
                        ] do
                        let result = FSharpScan.scan path $"#if {condition}\nlet x = unbox 1\n#endif"
                        Expect.equal (result.Skipped, result.Invalid) (None, None) condition
                        Expect.hasLength result.Occurrences 1 $"{path}: {condition}"

            testCase "a string that hides code in every parse that is needed is an error"
            <| fun () ->
                // Code with only A defined, but in a string with both or none of A and B.
                let condition = "#if (A && B) || (!A && !B)"
                let quotes = "\"\"\""

                let source =
                    lines
                        [
                            condition
                            $"let s = {quotes}"
                            "#endif"
                            "let x = unbox 1"
                            condition
                            quotes
                            "#endif"
                        ]

                Expect.isSome (scanText source).Skipped "not silently passed"

            testCase "a branch that no set of symbols reaches is ignored"
            <| fun () ->
                let result = scanText "#if A && !A\n)))\n#endif\nlet x = 1"

                Expect.equal (result.Skipped, result.Invalid) (None, None) "scanned"

            testCase "a string or comment that hides #if directives for some symbols is an error"
            <| fun () ->
                // With A but not B defined, the unbox is code; in the obvious parses it is in a comment or string.
                let quotes = "\"\"\""

                let source =
                    lines
                        [
                            "#if !A"
                            "(*"
                            "#endif"
                            "#if A && B"
                            $"let s = {quotes}"
                            "#endif"
                            "let x = unbox 1"
                            "#if A && B"
                            $"{quotes}"
                            "#endif"
                            "#if !A"
                            "*)"
                            "#endif"
                        ]

                Expect.isSome (scanText source).Skipped "not silently passed"

            for (name, rule, source, expected) in
                [
                    "a wildcard case that is hollow with only A defined",
                    "CG025",
                    [
                        "let f x ="
                        "    match x with"
                        "    | 1 -> ()"
                        "    | _ ->"
                        "#if !A"
                        "        log ()"
                        "#endif"
                        "#if B"
                        "        log ()"
                        "#endif"
                        "        ()"
                    ],
                    1
                    "a suppression with arguments from two blocks",
                    "CG002",
                    [
                        "[<SuppressMessage("
                        "#if A"
                        "    \"a\","
                        "#else"
                        "    \"b\","
                        "#endif"
                        "#if B"
                        "    \"c\""
                        "#else"
                        "    \"d\""
                        "#endif"
                        "  )>]"
                        "let x = 1"
                    ],
                    4
                    "a call from two blocks",
                    "CG023",
                    [
                        "let x ="
                        "#if A"
                        "    id"
                        "#else"
                        "    raise"
                        "#endif"
                        "#if B"
                        "        (exn \"a\")"
                        "#else"
                        "        (exn \"b\")"
                        "#endif"
                    ],
                    2
                ] do
                testCase $"a construct from several branches is found: {name}"
                <| fun () ->
                    let source = lines source
                    let result = scanText source
                    Expect.equal (result.Skipped, result.Invalid) (None, None) "scanned completely"
                    Expect.hasLength (scanFor rule source) expected source

            testCase "directives after other line ends than the compiler's are not silently passed"
            <| fun () ->
                for lineEnd in [ "\r"; "\u0085"; "\u2028"; "\u2029"; "\u000B"; "\u000C" ] do
                    for source in
                        [
                            $"let a = 1\n//c{lineEnd}#if EDITING\nlet x = unbox 1\n#endif"
                            $"let a = 1{lineEnd}#if EDITING\nlet x = unbox 1\n#endif"
                            $"#if A\nlet a = 1{lineEnd}#endif\nlet x = unbox 1"
                            $"#if A\nlet a = 1{lineEnd}#else\nlet x = unbox 1\n#endif"
                            $"#if A ||{lineEnd}EDITING\nlet x = unbox 1\n#endif"
                        ] do
                        let result = scanText source

                        Expect.isTrue (result.Skipped.IsSome || result.Occurrences.Length = 1) $"%A{source}: %A{result}"

            testCase "#if text inside strings and comments is ignored"
            <| fun () ->
                let source = "let s = \"\"\"\n#if A && !B\n\"\"\"\n(*\n#if C\n*)\nlet x = unbox 1"
                let result = scanText source
                Expect.equal (result.Skipped, result.Invalid) (None, None) "scanned"
                Expect.hasLength (scanFor "CG021" source) 1 "found"

            testCase "text like a directive that is hidden in every combination is accepted"
            <| fun () ->
                let source =
                    lines
                        [
                            "#if A"
                            "let x = unbox 1"
                            "#endif"
                            "let s = \"\"\""
                            "#if B"
                            "#else"
                            "#endif"
                            "\"\"\""
                            "(*"
                            "#if C"
                            "*)"
                            "let y = unbox 2"
                        ]

                let result = scanText source
                Expect.equal (result.Skipped, result.Invalid) (None, None) "scanned completely"
                Expect.equal (linesOf "CG021" source) [ 2; 12 ] "around it"

            testCase "a directive that is hidden in only some combinations is an error"
            <| fun () ->
                for (first, last) in [ "(*", "*)"; "let s = \"\"\"", "\"\"\"" ] do
                    let source =
                        lines
                            [
                                "#if A"
                                first
                                "#endif"
                                "#if B"
                                "let x = unbox 1"
                                "#endif"
                                "#if A"
                                last
                                "#endif"
                                "let y = 1"
                            ]

                    let result = scanText source
                    Expect.stringContains (Option.defaultValue "" result.Skipped) "hidden" first

            testCase "a chain of 32 symbols is scanned, one more is an error"
            <| fun () ->
                let source count =
                    lines
                        [
                            for i in 1..count do
                                (if i = 1 then "#if" else "#elif") + $" NET{i}"
                                $"let x{i} = unbox 1"

                            "#endif"
                        ]

                Expect.isNone (scanText (source 32)).Skipped "32 symbols"
                Expect.equal (linesOf "CG021" (source 32)) [ 2..2..64 ] "every branch"
                Expect.isSome (scanText (source 33)).Skipped "33 symbols"

            testCase "256 combinations are scanned, one more is an error"
            <| fun () ->
                let symbols = [ for i in 1..8 -> $"S{i}" ]

                let source = lines [ for i in 1..8 -> $"#if S{i}\nlet x{i} = unbox 1\n#endif" ]

                // Splits the combination with all eight symbols in two.
                let extra = "\n#if " + String.Join(" && ", symbols) + " && T\n#endif"

                Expect.isNone (scanText source).Skipped "256 combinations"
                Expect.equal (linesOf "CG021" source) [ 2..3..23 ] "every branch"
                Expect.isSome (scanText (source + extra)).Skipped "257 combinations"

            testCase "too many #if combinations are an error"
            <| fun () ->
                // Every branch needs its own set of symbols.
                let all = [ for i in 1..40 -> $"S{i}" ]

                let branch i =
                    let others = all |> List.filter ((<>) $"S{i}") |> List.truncate 11
                    let condition = String.Join(" && ", $"S{i}" :: (others |> List.map ((+) "!")))
                    $"#if {condition}\nlet x{i} = 1\n#endif"

                let many = lines [ for i in 1..40 -> branch i ]
                Expect.isSome (scanText many).Skipped "many branches"

                let condition =
                    String.Join(" && ", all |> List.mapi (fun i s -> if i % 2 = 0 then s else "!" + s))

                Expect.isSome (scanText $"#if {condition}\nlet x = 1\n#endif").Skipped "many symbols"

            testCase "#nowarn without a space is invalid, as for the compiler"
            <| fun () ->
                for source in [ "#nowarn\"40\""; "#nowarn(*c*)\"40\""; "#nowarn" ] do
                    Expect.isSome (scanText source).Invalid source

            testCase "nested #if in inactive code is scanned"
            <| fun () ->
                let source = "#if A\n#if B\nlet x = unbox 1\n#endif\n#endif"
                Expect.hasLength (scanFor "CG021" source) 1 "found"

            testCase "a line directive does not move the location"
            <| fun () ->
                for directive in [ "#line 100 \"z.fs\""; "# 100 \"z.fs\"" ] do
                    let o =
                        scanFor "CG021" $"let a = 1\n{directive}\nlet x = unbox 1" |> List.exactlyOne

                    Expect.equal (o.Location.Path, o.Location.StartLine) ("src/A.fs", 3) directive

            testCase "lines are counted like git does"
            <| fun () ->
                let o =
                    scanFor "CG021" "let a = \"\u2028\u0085\"\r\n\r\nlet x = unbox 1"
                    |> List.exactlyOne

                Expect.equal (o.Location.StartLine, o.Location.StartColumn) (3, 9) "position"

            testCase "an empty file is valid"
            <| fun () ->
                for text in [ ""; "\n"; "// only a comment" ] do
                    let result = scanText text
                    Expect.equal (result.Skipped, result.Invalid, result.Occurrences) (None, None, []) text
        ]

[<Tests>]
let hostileInputTests =
    let repeat n (s: string) = String.replicate n s

    oneAtATime "F#"
    <| testList
        "F# hostile input"
        [
            // A stack overflow cannot be caught: it would end the test run.
            for (name, condition) in
                [
                    "negations", repeat 500_000 "!" + "A"
                    "parentheses", repeat 300_000 "(" + "A" + repeat 300_000 ")"
                    "conjunctions", repeat 200_000 "A && " + "B"
                    // As long as a file may be.
                    "the longest disjunction", repeat 660_000 "A||" + "B"
                    "the longest nesting to the right", repeat 490_000 "A||(" + "B" + repeat 490_000 ")"
                ] do
                testCase $"a deeply nested #if condition does not crash the process: {name}"
                <| fun () ->
                    // Found or refused, but not passed in silence.
                    let result = scanText $"#if {condition}\nlet x = unbox 1\n#endif"

                    Expect.isTrue
                        (result.Skipped.IsSome || result.Invalid.IsSome || result.Occurrences.Length = 1)
                        "not silently passed"
        ]

/// On their own: next to other tests on a small machine, the measured time is that of the machine.
[<Tests>]
let boundedInputTests =
    let repeat n (s: string) = String.replicate n s

    testSequenced
    <| testList
        "F# hostile input, measured"
        [
            for (name, source) in
                [
                    "many conditions and a long run of underscores",
                    "// " + repeat 1_000_000 "_" + "\n" + repeat 40_000 "#if COMPILED\n#endif\n"
                    "many symbols and a long run of underscores",
                    "// "
                    + repeat 1_000_000 "_"
                    + "\n#if COMPILED"
                    + repeat 80_000 " || COMPILED"
                    + "\n#endif"
                    "many nested directives", repeat 120_000 "#if A\n" + repeat 120_000 "#endif\n"
                    "the longest condition", "#if " + repeat 2_000_000 "!" + "A\nlet x = unbox 1\n#endif"
                ] do
                testCase $"#if in a hostile file takes bounded time and memory: {name}"
                <| fun () -> expectBounded FSharpScan.scanText "src/A.fs" source |> ignore
        ]

/// One at a time: the first test measures time, the deeply nested files must finish within the time
/// limit, also on a slow machine, the random files take ten times as long next to other tests, and the
/// last test leaves a busy thread behind.
[<Tests>]
let sequencedTests =
    let repeat n (s: string) = String.replicate n s

    testSequenced
    <| testList
        "F# scans one at a time"
        [
            testCase "a file of 5 000 lines is scanned quickly once the parser is loaded"
            <| fun () ->
                let source =
                    String.Join(
                        "\n",
                        seq {
                            "module Big"

                            for i in 1..1_000 do
                                $"/// Function {i}."
                                $"let f{i} (x: int option) (names: string list) ="
                                "    match x with"
                                $"    | Some n when n > {i} -> names |> List.map (fun s -> s + string n) |> List.length"
                                $"    | _ -> unbox {i}"
                        }
                    )

                // The first scan also loads and compiles the parser, which happens once per run.
                scanText "let x = 1" |> ignore
                let watch = Stopwatch.StartNew()
                Expect.hasLength (scanFor "CG021" source) 1_000 "every occurrence"

                let budget =
                    if RuntimeInformation.IsOSPlatform OSPlatform.Windows then
                        3.0
                    else
                        1.0

                Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds budget) "fast"

            // A stack overflow cannot be caught: it would end the test run.
            for (name, source) in
                [
                    "lambdas", "let x = " + repeat 5_000 "fun x -> " + "1"
                    "conditionals", "let x = " + repeat 100_000 "if a then " + "1"
                    "matches", "let x = " + repeat 100_000 "match a with _ -> " + "1"
                    "operators", "let x = " + repeat 200_000 "1 + " + "1"
                    "members", "let x = a" + repeat 200_000 ".B()"
                    "sequences", "let x = " + repeat 200_000 "a;" + "1"
                    "function types", "let f (x: " + repeat 200_000 "int -> " + "int) = 1"
                    "or patterns", "let f x = match x with " + repeat 200_000 "1 | " + "_ -> ()"
                    "tuples", "let x = " + repeat 200_000 "1," + "1"
                    "parentheses", "let x = " + repeat 2_000 "(" + "1" + repeat 2_000 ")"
                    "applications", "let x = " + repeat 2_000 "unbox (" + "1" + repeat 2_000 ")"
                    "comments", "let x = unbox ( " + repeat 100_000 "(**)" + "1)"
                ] do
                testCase $"deep nesting does not crash the process: {name}"
                <| fun () ->
                    let result = scanText source
                    Expect.equal (result.Skipped, result.Invalid) (None, None) "scanned"

            testCase "a random file is scanned as every set of symbols compiles it, or is an error"
            <| fun () ->
                let random = Random 1
                // Without the snippet: in F# it is the source text, with all branches.
                let identify (o: Model.Occurrence) =
                    o.RuleId, o.Location.StartLine, o.Location.StartColumn

                let mutable complete = 0

                for _ in 1..200 do
                    let source = randomSource random

                    if (scanText source).Skipped.IsNone then
                        complete <- complete + 1

                        let symbolSets =
                            allSymbolSets
                            |> List.allPairs [ []; [ "COMPILED" ]; [ "INTERACTIVE" ]; [ "COMPILED"; "INTERACTIVE" ] ]
                            |> List.map (fun (implicit, symbols) -> implicit @ symbols)

                        expectEveryCombination identify scanText activeFSharp symbolSets source

                Expect.isGreaterThan complete 60 "files scanned completely"

            testCase "a file that takes the parser too long is given up on"
            <| fun () ->
                let source = "let x = " + String.replicate 100_000 "(" + "1"
                let watch = Stopwatch.StartNew()
                let result = Scanning.scanWithin shortLimit (FSharpScan.scanText "src/A.fs" source)
                Expect.isSome result.Skipped "skipped, not just invalid"
                Expect.isTrue result.TimedOut "timed out"
                Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 10.0) "given up on"
        ]
