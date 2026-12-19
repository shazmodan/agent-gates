module AgentGates.ChangeGuard.Tests.CSharpScanTests

open System
open System.Diagnostics
open Expecto
open Microsoft.CodeAnalysis
open Microsoft.CodeAnalysis.CSharp
open AgentGates.ChangeGuard
open AgentGates.ChangeGuard.Tests.HostileInput
open AgentGates.ChangeGuard.Tests.Preprocessed

let private scanFor (rule: string) (source: string) =
    (CSharpScan.scan "src/A.cs" source).Occurrences
    |> List.filter (fun o -> o.RuleId = rule)

/// Wraps statements in a method.
let private inMethod (statements: string) =
    "class C { async Task M() { " + statements + " } }"

let private inClass (members: string) = "class C { " + members + " }"

/// One test per source: the number of occurrences of a rule.
let private counts (rule: string) (cases: (string * string * int) list) =
    testList
        rule
        [
            for (name, source, expected) in cases do
                testCase name
                <| fun () -> Expect.equal (List.length (scanFor rule source)) expected source
        ]

/// Definitions that each double the size of the condition when it is written out, over this many symbols.
let private doublingDefinitions (symbols: int) : string =
    lines
        [
            for i in 1..60 do
                let before, after = i % symbols, (i + 1) % symbols
                $"#if B{before} != !B{before}\n#define B{after}\n#endif\n#if B{after} && !A\n#endif"
        ]

[<Tests>]
let countTests =
    testList
        "C# scan"
        [
            counts
                "CG001"
                [
                    "pragma disable with one code", "#pragma warning disable CS8602", 1
                    "one occurrence per code", "#pragma warning disable CS8602, CS1591", 2
                    "pragma disable without codes", "#pragma warning disable", 1
                    "restore is not a suppression", "#pragma warning restore CS8602", 0
                    "other pragmas are ignored", "#pragma checksum \"a\" \"{0}\" \"ab\"", 0
                    "text in a comment or string is ignored",
                    "// #pragma warning disable CS1\nclass C { string s = \"#pragma warning disable CS1\"; }",
                    0
                    "a pragma at the end of the file", "class C { }\n#pragma warning disable CS1", 1
                ]
            counts
                "CG002"
                [
                    "attribute on a member", inClass "[SuppressMessage(\"a\", \"b\")] void M() { }", 1
                    "assembly attribute", "[assembly: SuppressMessage(\"a\", \"b\")]", 1
                    "qualified name with suffix",
                    "[System.Diagnostics.CodeAnalysis.SuppressMessageAttribute(\"a\", \"b\")] class C { }",
                    1
                    "another attribute", "[Obsolete] class C { }", 0
                ]
            counts
                "CG010"
                [
                    "postfix !", inMethod "var x = a!.B!;", 2
                    "logical not and inequality", inMethod "var x = !a && b != c;", 0
                ]
            counts
                "CG011"
                [
                    "local, parameter, return type and cast",
                    inClass "dynamic F(dynamic p) { dynamic l = (dynamic)p; return l; }",
                    4
                    "type argument and array", inClass "List<dynamic> a; dynamic[] b;", 2
                    "a variable named dynamic", inMethod "var x = dynamic + 1;", 0
                ]
            counts
                "CG012"
                [
                    ".Result", inMethod "var x = task.Result;", 1
                    "?.Result", inMethod "var x = task?.Result;", 1
                    ".Wait()", inMethod "task.Wait();", 1
                    ".Wait(timeout)", inMethod "task.Wait(1000);", 1
                    ".GetAwaiter().GetResult()", inMethod "task.GetAwaiter().GetResult();", 1
                    ".ConfigureAwait(false).GetAwaiter().GetResult()",
                    inMethod "task.ConfigureAwait(false).GetAwaiter().GetResult();",
                    1
                    "(x.GetAwaiter()).GetResult()", inMethod "(task.GetAwaiter()).GetResult();", 1
                    "awaited task", inMethod "var x = await task;", 0
                    "a method called Result", inMethod "var x = a.Result();", 0
                    "assignment to a Result property", inMethod "a.Result = 1;", 0
                    "GetResult on something else", inMethod "a.GetResult();", 0
                    "a type named Result", inClass "Api.Result r;", 0
                    // Documented false positive: without a semantic model, any property called
                    // Result looks like Task<T>.Result (docs/rules/CG012.md).
                    "known false positive: Result on a non-task", inMethod "var x = validation.Result;", 1
                ]
            counts
                "CG013"
                [
                    "async void method", inClass "async void M() { }", 1
                    "async void local function", inMethod "async void L() { }", 1
                    "event handler", inClass "private async void OnClick(object sender, EventArgs e) { }", 0
                    "nullable sender and derived args",
                    inClass "async void OnClick(object? sender, System.Windows.RoutedEventArgs e) { }",
                    0
                    "two parameters that are not a handler's", inClass "async void M(string s, EventArgs e) { }", 1
                    "async Task", inClass "async Task M() { }", 0
                    "void without async", inClass "void M() { }", 0
                ]
            counts
                "CG014"
                [
                    "catch without type", inMethod "try { } catch { }", 1
                    "catch Exception", inMethod "try { } catch (Exception) { }", 1
                    "only a comment", inMethod "try { } catch (Exception e) { /* ignored */ }", 1
                    "only an empty statement", inMethod "try { } catch { ; }", 1
                    "handled", inMethod "try { } catch { Log(); }", 0
                    "rethrown", inMethod "try { } catch { throw; }", 0
                ]
            counts
                "CG015"
                [
                    "disable", "#nullable disable", 1
                    "disable warnings", "#nullable disable warnings", 1
                    "enable and restore", "#nullable enable\n#nullable restore", 0
                ]
        ]

[<Tests>]
let detailTests =
    testList
        "C# scan details"
        [
            testCase "the enclosing symbol is namespace, type and member"
            <| fun () ->
                let symbol source =
                    (scanFor "CG010" source |> List.exactlyOne).EnclosingSymbol

                Expect.equal (symbol "namespace A.B; class C { int M() => x!; }") "A.B.C.M" "file-scoped namespace"

                Expect.equal
                    (symbol "namespace A { namespace B { struct C { class D { int P => x!; } } } }")
                    "A.B.C.D.P"
                    "nested"

                Expect.equal (symbol "class C { C() { x!.Y(); } }") "C..ctor" "constructor"
                Expect.equal (symbol "class C { int f = x!; }") "C.f" "field"
                Expect.equal (symbol "class C { int M() { int L() => x!; return 1; } }") "C.M.L" "local function"

            testCase "formatting and comments do not change the snippet"
            <| fun () ->
                let snippet source =
                    (scanFor "CG012" (inMethod source) |> List.exactlyOne).Snippet

                Expect.equal
                    (snippet "var x = client\n    // wait\n    .GetAsync( url )\n    .Result;")
                    (snippet "var x = client.GetAsync(url).Result;")
                    "same snippet"

            testCase "changing only the justification does not change a SuppressMessage snippet"
            <| fun () ->
                let snippet justification =
                    (scanFor
                        "CG002"
                        ("[SuppressMessage(\"a\", \"b\", Justification = \""
                         + justification
                         + "\")] class C { }")
                     |> List.exactlyOne)
                        .Snippet

                Expect.equal (snippet "x") (snippet "y") "same snippet"

            testCase "a warning number has the same snippet with and without the CS prefix"
            <| fun () ->
                let snippet code =
                    (scanFor "CG001" ("#pragma warning disable " + code) |> List.exactlyOne).Snippet

                Expect.equal (snippet "8602") (snippet "CS8602") "same snippet"

            testCase "code behind any #if branch is scanned, and reported once"
            <| fun () ->
                let source =
                    String.Join(
                        "\n",
                        [
                            "#if NET8_0"
                            "class A { int M() => x!; }"
                            "#else"
                            "class B { int M() => y!; }"
                            "#endif"
                            "class C { int M() => z!; }"
                        ]
                    )

                let found =
                    scanFor "CG010" source
                    |> List.map (fun o -> o.Location.StartLine, o.EnclosingSymbol)

                Expect.equal found [ 2, "A.M"; 4, "B.M"; 6, "C.M" ] "all branches, no duplicates"

            testCase "line numbers count like git's: only \\n ends a line"
            <| fun () ->
                // Roslyn also ends lines at U+2028, U+0085 and a lone \r. Following it would move
                // every later occurrence off the lines that git reports as added.
                let source =
                    "// a\u2028// b\u0085// c\rclass X { }\r\n#pragma warning disable CS1\r\n"

                let o = scanFor "CG001" source |> List.exactlyOne
                Expect.equal (o.Location.StartLine, o.Location.StartColumn) (2, 1) "second git line"

            testCase "broken code is still scanned"
            <| fun () ->
                let source = "class C { void M( { x!.; \n#pragma warning disable CS1\n"
                Expect.isNonEmpty (scanFor "CG001" source) "pragma found"

            testCase "ordinary deep nesting is scanned completely"
            <| fun () ->
                let source =
                    inMethod (
                        "var x = "
                        + String.replicate 1_000 "("
                        + "y!"
                        + String.replicate 1_000 ")"
                        + ";"
                    )

                let result = CSharpScan.scan "src/A.cs" source
                Expect.isNone result.Skipped "fully scanned"
                Expect.equal (List.length (scanFor "CG010" source)) 1 "found inside"

            testCase "shortening text never splits a surrogate pair"
            <| fun () ->
                // Both alignments, so that one of them has a pair across each length limit.
                for prefix in [ ""; "a" ] do
                    let source = inMethod ("F(\"" + prefix + String.replicate 1_000 "😀" + "\")!.G();")
                    let o = scanFor "CG010" source |> List.exactlyOne

                    for text in [ o.Message; o.Snippet ] do
                        Expect.isFalse (text.EnumerateRunes() |> Seq.contains Text.Rune.ReplacementChar) "valid UTF-16"

            testCase "an #if is found after every character the compiler treats as white space"
            <| fun () ->
                for space in [ " "; "\t"; "\u000C"; "\u001A"; "\uFEFF"; "\u00A0"; "/**/" ] do
                    for symbol in [ "X"; "\\u0058" ] do
                        let code = "class A { int M() => x!; }"

                        // When the line is no directive, the code is active and found anyway.
                        let source = "class B { }\n" + space + "#if " + symbol + "\n" + code + "\n#endif"
                        Expect.hasLength (scanFor "CG010" source) 1 $"after %A{space}, symbol {symbol}"

            testCase "enclosing symbols have bounded length and stay distinct"
            <| fun () ->
                let name = String('N', 300)
                let nested = String.replicate 50 ("class " + name + " { ")
                let source = nested + "int A() => x!; int B() => x!;"

                let symbols = scanFor "CG010" source |> List.map (fun o -> o.EnclosingSymbol)
                Expect.hasLength (List.distinct symbols) 2 "distinct"
                Expect.all symbols (fun s -> s.Length <= 1_500) "bounded"

            testCase "?. names its receiver in the snippet"
            <| fun () ->
                let snippet source =
                    (scanFor "CG012" (inMethod source) |> List.exactlyOne).Snippet

                Expect.stringStarts (snippet "var x = first?.Result;") "first" "member"
                Expect.stringStarts (snippet "second?.GetAwaiter().GetResult();") "second" "call chain"

            oneAtATime "C#"
            <| testList
                "hostile nesting does not crash the process"
                [
                    // A stack overflow cannot be caught: it would end the test run.
                    let repeat n (s: string) = String.replicate n s

                    for (name, source) in
                        [
                            "parentheses", inMethod ("var x = " + repeat 200_000 "(" + "1;")
                            "parentheses balanced by comments", inMethod ("var x = " + repeat 100_000 "( /*)*/" + "1;")
                            "generics", inMethod (repeat 200_000 "A<" + " x;")
                            "brackets", inMethod ("var x = " + repeat 200_000 "[" + "1;")
                            "blocks", inMethod (repeat 200_000 "{")
                            "interpolated strings", inMethod ("var x = " + repeat 40_000 "$\"{" + "1;")
                            "interpolated strings within the limit", inMethod ("var x = " + repeat 9_000 "$\"{" + "1;")
                            "many interpolated strings", inMethod ("var x = " + repeat 400_000 "$\"{" + "1;")
                            "parentheses in an interpolation",
                            inMethod ("var x = $\"{" + repeat 200_000 "(" + "1" + repeat 200_000 ")" + "}\";")
                            "unary operators", inMethod ("var x = " + repeat 200_000 "- " + "1;")
                            "lambdas", inMethod ("var x = " + repeat 100_000 "a => " + "1;")
                            "conditionals", inMethod ("var x = " + repeat 100_000 "a ? b : " + "1;")
                            "if statements", inMethod (repeat 100_000 "if (a) " + ";")
                            "binary operators", inMethod ("var x = 1" + repeat 200_000 " + a" + ";")
                            "member accesses", inMethod ("var x = a" + repeat 200_000 ".Result" + ";")
                            "conditional accesses", inMethod ("var x = a" + repeat 100_000 "?.Result" + ";")
                            "namespaces", repeat 100_000 "namespace A { "
                        ] do
                        testCase name
                        <| fun () ->
                            let watch = Stopwatch.StartNew()
                            CSharpScan.scan "src/A.cs" source |> ignore
                            // Quadratic time would take minutes.
                            Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 30.0) "linear time"
                ]

            testCase "nesting beyond the limit is reported as not fully scanned"
            <| fun () ->
                let source = inMethod ("var x = " + String.replicate 200_000 "(" + "1;")
                Expect.isSome (CSharpScan.scan "src/A.cs" source).Skipped "skipped reason"
        ]

/// Checks that a file is scanned completely, with CG010 exactly on these lines.
let private scansLines (expected: int list) (name: string) (source: string) =
    let result = CSharpScan.scan "src/A.cs" source
    Expect.isNone result.Skipped name
    let found = result.Occurrences |> List.filter (fun o -> o.RuleId = "CG010")
    Expect.equal (found |> List.map (fun o -> o.Location.StartLine)) expected name

/// A random file with nested directives, with constructs that are put together from several branches,
/// and with strings and comments that may span directives.
let private randomSource (random: Random) : string =
    let source =
        RandomSource(random, [ "&&"; "||"; "=="; "!=" ], [ "A"; "B"; "C"; "A"; "B"; "C"; "true"; "False"; "\\u0041" ])

    let symbolLine () =
        source.Pick [ "#define "; "#undef "; "//" ] + source.Pick [ "A"; "B"; "C" ]

    let mutable members = 0

    let simple () =
        members <- members + 1

        match source.Next 60 with
        | 0 -> "/*"
        | 1 -> "*/"
        | 2 -> $"string s{members} = @\""
        | 3 -> "\";"
        | 4 -> $"/**/ object f{members} = x!; /*"
        // Raw strings, and interpolated strings with holes that span lines.
        | 5 -> $"string s{members} = \"\"\""
        | 6 -> "\"\"\";"
        | 7 -> $"string s{members} = $@\"a {{"
        | 8 -> "y! } b\";"
        | 9 -> $"string s{members} = $\"\"\""
        | 10 -> "{"
        | 11 -> "}"
        | 12 -> $"char c{members} = '\"';"
        | 13 -> $"char c{members} = '\\'';"
        | 14 -> $"string s{members} = $\"{{y!.B(\"}}\")}} /*\";"
        | _ -> $"object f{members} = x!;"

    /// A member whose parts come from blocks of their own.
    let split () =
        members <- members + 1

        match source.Next 4 with
        | 0 ->
            [ $"void M{members}() {{ try {{ }} catch {{" ]
            @ source.Block(1, (fun () -> source.Pick [ ";"; "Log();"; "// none" ]))
            @ source.Block(1, (fun () -> source.Pick [ ";"; "Log();" ]))
            @ [ "} }" ]
        | 1 ->
            [ $"object P{members} => t" ]
            @ source.Block(1, (fun () -> source.Pick [ ".GetAwaiter()"; ".B"; "!" ]))
            @ source.Block(1, (fun () -> source.Pick [ ".GetResult()"; ".Result"; ".Wait()" ]))
            @ [ ";" ]
        | 2 ->
            source.Block(1, (fun () -> source.Pick [ "async"; "public" ]))
            @ source.Block(1, (fun () -> source.Pick [ "void"; "Task" ]))
            @ [ $"N{members}() {{ }}" ]
        | _ ->
            [ "[SuppressMessage(" ]
            @ source.Block(1, (fun () -> source.Pick [ "\"a\","; "\"b\"," ]))
            @ source.Block(1, (fun () -> source.Pick [ "\"c\""; "\"d\"" ]))
            @ [ $")] int G{members};" ]

    lines (
        source.Block(2, symbolLine)
        @ [ "class K {" ]
        @ source.Block(2, simple)
        @ split ()
        @ source.Block(1, simple)
        @ split ()
        @ [ "}" ]
    )

[<Tests>]
let conditionalTests =
    let code = "class A { int M() => x!; }"

    testList
        "C# conditional compilation"
        [
            for (name, source, expected) in
                [
                    "a mix of defined and undefined", [ "#if A && !B"; code; "#endif" ], [ 2 ]
                    "the other way around", [ "#if !A && B"; code; "#endif" ], [ 2 ]
                    "elif", [ "#if A"; "#elif B"; code; "#endif" ], [ 3 ]
                    "else after elif", [ "#if !A"; "#elif B"; "#else"; code; "#endif" ], [ 4 ]
                    "nested with opposite conditions", [ "#if A"; "#if !B"; code; "#endif"; "#endif" ], [ 3 ]
                    "every branch once",
                    [ "#if A && !B"; code; "#elif B"; code; "#else"; code; "#endif"; code ],
                    [ 2; 4; 6; 8 ]
                    "equality", [ "#if A == B"; "#elif A != true"; code; "#endif" ], [ 3 ]
                    "inequality", [ "#if (A != B) && B"; code; "#endif" ], [ 2 ]
                    "literals", [ "#if A && true && !false && !B"; code; "#endif" ], [ 2 ]
                    "escaped symbols", [ "#if \\u0041 && !A"; ")))"; "#elif A && !\\u0042"; code; "#endif" ], [ 4 ]
                    "a keyword as a symbol", [ "#if class && !A"; code; "#endif" ], [ 2 ]
                    // The compiler reads an identifier like `True` as a literal, not as a symbol.
                    "a literal in another case",
                    [ "#if True && !FALSE && tr\\u0075e && A && !B"; code; "#endif" ],
                    [ 2 ]
                    "a branch that only a literal in another case rules out",
                    [ "#if !True"; ")))"; "#endif"; code ],
                    [ 4 ]
                    "a branch that no set reaches", [ "#if A && !A"; "\" /* )))"; "#endif"; code ], [ 4 ]
                    "a missing condition", [ "#if A && !A"; "#if"; "#endif"; "#endif"; code ], [ 5 ]
                    "white space around '#'", [ "\u00A0#\u2003if A && !B"; code; "\t# endif" ], [ 2 ]
                ] do
                testCase $"every reachable branch is scanned: {name}"
                <| fun () -> scansLines expected name (lines source)

            for (name, source, expected) in
                [
                    "a defined symbol", [ "#define A"; "#if A && !B"; code; "#endif" ], [ 3 ]
                    "a branch that #define rules out", [ "#define A"; "#if !A"; ")))"; "#endif"; code ], [ 5 ]
                    "a branch that #undef rules out", [ "#undef A"; "#if A"; ")))"; "#else"; code; "#endif" ], [ 5 ]
                    "#define after #undef", [ "#undef A"; "#define A"; "#if A && !B"; code; "#endif" ], [ 4 ]
                    "a condition before the #define",
                    [ "#if !A && B"; "#define A"; "#endif"; "#if A && B"; code; "#endif" ],
                    [ 5 ]
                    "#define in a branch", [ "#if A && !B"; "#define C"; "#endif"; "#if C"; code; "#endif" ], [ 5 ]
                    "#undef in a branch",
                    [
                        "#if A"
                        "#undef B"
                        "#endif"
                        "#if !A && B"
                        code
                        "#elif B"
                        ")))"
                        "#endif"
                    ],
                    [ 5 ]
                    "a chain of definitions",
                    [
                        "#if A && !B"
                        "#define C"
                        "#else"
                        "#undef C"
                        "#endif"
                        "#if C"
                        "#define D"
                        "#endif"
                        "#if D && !E"
                        code
                        "#endif"
                    ],
                    [ 10 ]
                    "an escaped name", [ "#undef \\u0041"; "#if A"; ")))"; "#endif"; code ], [ 5 ]
                    "#define in a comment", [ "/*"; "#define A"; "*/"; "#if !A && B"; code; "#endif" ], [ 5 ]
                    "defining a literal has no effect",
                    [ "#define False"; "#if False"; ")))"; "#elif A && !B"; code; "#endif" ],
                    [ 5 ]
                ] do
                testCase $"#define and #undef in the file are followed: {name}"
                <| fun () -> scansLines expected name (lines source)

            for (name, source) in
                [
                    "a comment and a string",
                    [
                        "#if !A"
                        "/*"
                        "#endif"
                        "#if A && B"
                        "/* \" "
                        "#endif"
                        code
                        "#if A && B"
                        "*/"
                        "#endif"
                        "#if !A"
                        "*/"
                        "#endif"
                    ]
                    // Code with only A defined, but in a comment with both or none of A and B.
                    "a comment in every parse that is needed",
                    [
                        "#if (A && B) || (!A && !B)"
                        "/*"
                        "#endif"
                        code
                        "#if (A && B) || (!A && !B)"
                        "*/"
                        "#endif"
                    ]
                    "a verbatim string",
                    [
                        "#if A == B"
                        "class S { string s = @\""
                        "#endif"
                        code
                        "#if A == B"
                        "\"; }"
                        "#endif"
                    ]
                    "a raw string",
                    [
                        "#if A == B"
                        "class S { string s = \"\"\""
                        "#endif"
                        code
                        "#if A == B"
                        "\"\"\"; }"
                        "#endif"
                    ]
                    // If the comment were taken for a definition, `A && !B` would look unreachable.
                    "a #define in a comment in a branch",
                    [ "#if A"; "/*"; "#define B"; "*/"; "#endif"; "#if A && !B"; code; "#endif" ]
                ] do
                testCase $"directives hidden for some symbols are an error: {name}"
                <| fun () -> Expect.isSome (CSharpScan.scan "src/A.cs" (lines source)).Skipped "not silently passed"

            for (name, rule, source, expected) in
                [
                    "a catch that is empty with only A defined",
                    "CG014",
                    [
                        "class C { void M() { try { } catch {"
                        "#if !A"
                        "Log();"
                        "#endif"
                        "#if B"
                        "Log();"
                        "#endif"
                        "} } }"
                    ],
                    1
                    "a call from two blocks",
                    "CG012",
                    [
                        "class C { object P => t"
                        "#if A"
                        ".B()"
                        "#else"
                        ".GetAwaiter()"
                        "#endif"
                        "#if B"
                        ".GetResult();"
                        "#else"
                        ".D();"
                        "#endif"
                        "}"
                    ],
                    1
                    "a method that is async in one block and void in another",
                    "CG013",
                    [
                        "class C {"
                        "#if A"
                        "async"
                        "#endif"
                        "#if B"
                        "Task"
                        "#else"
                        "void"
                        "#endif"
                        "M() { } }"
                    ],
                    1
                    "a suppression with arguments from two blocks",
                    "CG002",
                    [
                        "[SuppressMessage("
                        "#if A"
                        "\"a\","
                        "#else"
                        "\"b\","
                        "#endif"
                        "#if B"
                        "\"c\""
                        "#else"
                        "\"d\""
                        "#endif"
                        ")] class C { }"
                    ],
                    4
                    "with #define",
                    "CG014",
                    [
                        "#if A"
                        "#define C"
                        "#endif"
                        "class C { void M() { try { } catch {"
                        "#if C"
                        "Log();"
                        "#endif"
                        "#if !B"
                        "Log();"
                        "#endif"
                        "} } }"
                    ],
                    1
                ] do
                testCase $"a construct from several branches is found: {name}"
                <| fun () ->
                    let source = lines source
                    Expect.isNone (CSharpScan.scan "src/A.cs" source).Skipped "scanned completely"
                    Expect.hasLength (scanFor rule source) expected source

            testCase "a condition that is too large with the definitions filled in is an error"
            <| fun () ->
                // X stands for about 1 000 nodes, and the file tests only three symbols.
                let source uses =
                    lines
                        [
                            "#if " + String.replicate 500 "A==" + "B"
                            "#define X"
                            "#endif"
                            "#if " + String.Join("||", List.replicate uses "X")
                            "#endif"
                            "class C { int M() => x!; }"
                        ]

                Expect.isNone (CSharpScan.scan "a.cs" (source 5)).Skipped "below the limit"
                Expect.isSome (CSharpScan.scan "a.cs" (source 15)).Skipped "above the limit"

            testCase "definitions that double the condition each time are refused without waiting"
            <| fun () ->
                for symbols in [ 12; 61 ] do
                    let result = CSharpScan.scan "a.cs" (doublingDefinitions symbols)
                    Expect.isSome result.Skipped $"{symbols} symbols: refused"
                    Expect.isFalse result.TimedOut $"{symbols} symbols: by the size limit"

            testCase "a chain of 32 symbols is scanned, one more is an error"
            <| fun () ->
                let source count =
                    lines
                        [
                            for i in 1..count do
                                (if i = 1 then "#if" else "#elif") + $" NET{i}"
                                code

                            "#endif"
                        ]

                scansLines [ 2..2..64 ] "32 symbols" (source 32)
                Expect.isSome (CSharpScan.scan "src/A.cs" (source 33)).Skipped "33 symbols"

            testCase "256 combinations are scanned, one more is an error"
            <| fun () ->
                let symbols = [ for i in 1..8 -> $"S{i}" ]
                let source = lines [ for s in symbols -> $"#if {s}\n{code}\n#endif" ]
                // Splits the combination with all eight symbols in two.
                let extra = "\n#if " + String.Join("&&", symbols) + "&&T\n#endif"

                scansLines [ 2..3..23 ] "256 combinations" source
                Expect.isSome (CSharpScan.scan "src/A.cs" (source + extra)).Skipped "257 combinations"

            testCase "a branch that only the whole search shows to be unreachable is ignored"
            <| fun () ->
                let parity = String.Join("==", [ for i in 1..10 -> $"S{i}" ])
                scansLines [] "unreachable" $"#if ({parity})&&!({parity})\n{code}\n#endif"

            testCase "every combination of eight independent symbols is scanned, more are an error"
            <| fun () ->
                let source count =
                    lines
                        [
                            for i in 1..count do
                                yield! [ $"#if S{i}"; $"class C{i} {{ }}"; "#endif" ]
                        ]

                Expect.isNone (CSharpScan.scan "src/A.cs" (source 8)).Skipped "256 combinations"
                Expect.isSome (CSharpScan.scan "src/A.cs" (source 9)).Skipped "512 combinations"

            testCase "branches that exclude each other do not multiply"
            <| fun () ->
                let source =
                    lines
                        [
                            for _ in 1..20 do
                                for i in 1..12 do
                                    (if i = 1 then "#if" else "#elif") + $" NET{i}"
                                    code

                                "#endif"
                        ]

                Expect.isNone (CSharpScan.scan "src/A.cs" source).Skipped "13 combinations"

            testCase "every spelling that Roslyn reads as a condition is counted before parsing"
            <| fun () ->
                // Roslyn recurses for each parenthesis, so a condition that is not counted can end the process.
                let characters =
                    [
                        for c in '\000' .. '\uFFFF' do
                            match Char.GetUnicodeCategory c with
                            | Globalization.UnicodeCategory.Control
                            | Globalization.UnicodeCategory.Format
                            | Globalization.UnicodeCategory.SpaceSeparator
                            | Globalization.UnicodeCategory.LineSeparator
                            | Globalization.UnicodeCategory.ParagraphSeparator
                            | Globalization.UnicodeCategory.ConnectorPunctuation -> string c
                            | _ when c < '\128' -> string c
                            | _ -> ()
                        "\u0301"
                        "\u0660"
                        "\u00E9"
                        "\\u0020"
                        "\\u200D"
                        "\U000E0001"
                        "/**/"
                    ]

                let spellings (c: string) =
                    [
                        $"{c}#if "
                        $"#{c}if "
                        $"#i{c}f "
                        $"#if{c}"
                        $"#if A\n#{c}elif "
                        $"#if A\n#elif{c}"
                        $"class C {{ }}{c}#if "
                    ]

                let isCondition (trivia: SyntaxTrivia) =
                    match trivia.GetStructure() with
                    | :? Syntax.ConditionalDirectiveTriviaSyntax as d -> d.Condition.ToString().Contains "(A)"
                    | _ -> false

                let mutable read = 0

                for spelling in characters |> List.collect spellings do
                    let tree = CSharpSyntaxTree.ParseText(spelling + "(A)\n#endif")

                    if tree.GetRoot().DescendantTrivia() |> Seq.exists isCondition then
                        read <- read + 1
                        let source = spelling + String.replicate 2_001 "(" + "A\n#endif"
                        Expect.isSome (CSharpScan.scan "src/A.cs" source).Skipped $"%A{spelling}"

                Expect.isGreaterThan read 100 "spellings that Roslyn accepts"

            testCase "only literals are constants"
            <| fun () ->
                // U+017F is an 's' when case is ignored in the Unicode way; the compiler does not do that.
                scansLines [ 2 ] "long s" (lines [ "#if fal\u017Fe && !A"; code; "#endif" ])

            testCase "a condition at the limit is scanned, and one more character is refused"
            <| fun () ->
                let source count =
                    "#if " + String.replicate count "!" + "A\n" + code + "\n#endif"

                scansLines [ 2 ] "at the limit" (source 2_000)
                Expect.isSome (CSharpScan.scan "src/A.cs" (source 2_001)).Skipped "beyond"

            testCase "text like directives does not count as branches"
            <| fun () ->
                let source count =
                    "class C { string s = @\"\n"
                    + String.replicate count "#if A\n#else\n#endif\n"
                    + "\"; int M() => x!; }"

                Expect.isNone (CSharpScan.scan "src/A.cs" (source 10_000)).Skipped "no directives"
                // Roslyn's stack comes first: the text does not show whether these are directives.
                Expect.isSome (CSharpScan.scan "src/A.cs" (source 10_001)).Skipped "too many to be safe"

            testCase "malformed directives are scanned, not called hidden"
            <| fun () ->
                for source in
                    [
                        $"#if A\n#region\n#endif\n#endregion\n{code}"
                        $"#if A\n#region\n#else\n#endif\n{code}"
                        $"#if A\n#if B\n#else\n#else\n{code}\n#endif\n#endif"
                        $"#if A\n#else\n#elif B\n#endif\n{code}"
                    ] do
                    // The compiler rejects these files whatever is defined, but every parse sees the
                    // same directives, so nothing is hidden.
                    scansLines [ 5 ] source source

            testCase "text like a directive that is hidden in every combination is accepted"
            <| fun () ->
                let source =
                    lines
                        [
                            "#if A"
                            code
                            "#endif"
                            "/*"
                            "#if B"
                            "#else"
                            "*/"
                            "class S { string s = @\""
                            "#if C"
                            "#endif"
                            "\"; int M() => y!; }"
                        ]

                scansLines [ 2; 11 ] "scanned" source

            testCase "a directive that is hidden in only some combinations is an error"
            <| fun () ->
                for (first, last) in [ "/*", "*/"; "class S { string s = @\"", "\"; }" ] do
                    let source =
                        lines [ "#if A"; first; "#endif"; "#if B"; code; "#endif"; "#if A"; last; "#endif" ]

                    let result = CSharpScan.scan "src/A.cs" source
                    Expect.stringContains (Option.defaultValue "" result.Skipped) "hidden" first

            testCase "hidden directives are recognized after every line end and white space"
            <| fun () ->
                for newLine in [ "\n"; "\r"; "\r\n"; "\u0085"; "\u2028"; "\u2029" ] do
                    for (before, after) in [ "", ""; " \t", " "; "\uFEFF", "\u00A0"; "\u001A\u000B", "\u3000\u000C" ] do
                        let hash = before + "#" + after

                        let source =
                            String.Join(
                                newLine,
                                [ "#if A == B"; "/*"; $"{hash}endif"; code; $"{hash}if A == B"; "*/"; "#endif" ]
                            )

                        Expect.isSome (CSharpScan.scan "src/A.cs" source).Skipped $"%A{newLine} %A{hash}"

            testCase "text like a directive in a string or comment is ignored in a file without directives"
            <| fun () ->
                let source =
                    "/*\n#if A\n*/\nclass C { string s = @\"\n#if B && !C\n#endif\n\"; int M() => x!; }"

                scansLines [ 7 ] "scanned" source

            testCase "a selector or word that starts like a directive is not one"
            <| fun () ->
                let source =
                    lines
                        [
                            "#if A && !B"
                            code
                            "#endif"
                            "class S { string s = @\""
                            "#iframe { }"
                            "\"; }"
                        ]

                scansLines [ 2 ] "scanned" source

            testCase "too many #if combinations are an error"
            <| fun () ->
                let all = [ for i in 1..40 -> $"S{i}" ]

                let branch i =
                    let others = all |> List.filter ((<>) $"S{i}") |> List.truncate 11
                    let condition = String.Join(" && ", $"S{i}" :: (others |> List.map ((+) "!")))
                    $"#if {condition}\n#endif"

                let skipped source =
                    (CSharpScan.scan "src/A.cs" source).Skipped

                Expect.isSome (skipped (lines [ for i in 1..40 -> branch i ])) "many parses"
                Expect.isNone (skipped (lines [ for i in 1..10 -> branch i ])) "a few parses"

                let condition =
                    String.Join(" && ", all |> List.mapi (fun i s -> if i % 2 = 0 then s else "!" + s))

                Expect.isSome (skipped $"#if {condition}\n#endif") "many symbols"
                Expect.isSome (skipped (String.replicate 1_001 "#if A\n#endif\n")) "many branches"
                Expect.isNone (skipped (String.replicate 1_000 "#if A\n#endif\n")) "the most branches"

        ]

[<Tests>]
let deepSyntaxTests =
    oneAtATime "C#"
    <| testList
        "C# deep syntax"
        [
            testCase "very deep expressions finish quickly"
            <| fun () ->
                // Postfix operators nest one syntax level each, without the parser's recursion limit.
                let source = inMethod ("var x = a" + String.replicate 100_000 "!" + ";")
                let watch = Stopwatch.StartNew()
                let found = scanFor "CG010" source
                Expect.equal found.Length 100_000 "every operator"
                Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 20.0) "linear time"
        ]

/// One at a time, because the time of each is checked.
[<Tests>]
let hostileInputTests =
    oneAtATime "C#"
    <| testList
        "C# hostile input"
        [
            for opening in [ "("; "A<"; "["; "{"; "(int, (" ] do
                testCase $"nesting just under the limit is parsed without a crash: {opening}"
                <| fun () ->
                    let levels =
                        1_900 / (opening |> Seq.filter (fun c -> "(<[{".Contains c) |> Seq.length)

                    CSharpScan.scan "src/A.cs" (inMethod ("var x = " + String.replicate levels opening + "1;"))
                    |> ignore

            // A stack overflow cannot be caught: it would end the test run.
            for (name, source) in
                [
                    let repeat n (s: string) = String.replicate n s

                    let after condition =
                        $"#if {condition}\nclass A {{ int M() => x!; }}\n#endif"

                    "negations", after (repeat 1_900_000 "!" + "A")
                    "open parentheses", after (repeat 1_900_000 "(" + "A")
                    "parentheses", after (repeat 900_000 "(" + "A" + repeat 900_000 ")")
                    "conjunctions", after (repeat 600_000 "A&&" + "B")
                    "equalities", after (repeat 600_000 "A==" + "B")
                    "equalities without operands", after (repeat 900_000 "==")
                    "parentheses in elif", "#if A\n#elif " + repeat 1_900_000 "(" + "\n#endif"
                    "parentheses after code", "class C { } #if " + repeat 1_900_000 "("
                    "parentheses in inactive code", "#if A\n#if " + repeat 1_900_000 "("
                    "nested directives", repeat 150_000 "#if A\n" + repeat 120_000 "#endif\n"
                    "nested directives without an end", repeat 480_000 "#if\n"
                    "elif", "#if A\n" + repeat 240_000 "#elif B\n"
                    "regions", "#if !A\n" + repeat 240_000 "#region\n" + "#endif"

                    "definitions",
                    "#if A\n"
                    + repeat 95_000 "#define B\n#undef B\n"
                    + "#endif\n#if B && !C\n#endif"
                    // Each definition doubles the size of the condition when it is written out.
                    "definitions that build on each other", doublingDefinitions 12
                    "definitions that build on each other, each with its own symbol", doublingDefinitions 61

                    "deep conditions that build on each other",
                    repeat 900 ("#if " + repeat 450 "!(A==" + "\n#define A\n#endif\n")
                    // Only known to be unreachable when all 11 symbols are decided, so every set of them
                    // is tried for every one of these branches.
                    "branches that no set reaches",
                    (let parity = String.Join("==", [ for i in 1..240 -> $"S{i % 11}" ])
                     repeat 500 $"#if ({parity})&&!({parity})\n#endif\n")

                    "marks on one line", "// " + repeat 900_000 "# "
                    "marks with white space", "//" + repeat 10_000 ("#" + repeat 180 " ")

                    "many symbols",
                    lines
                        [
                            for i in 1..900 ->
                                "#if "
                                + String.Join("|", [ for j in 1..200 -> $"|S{i}_{j}" ]).Substring(1)
                                + "\n#endif"
                        ]

                    "occurrences in every parse",
                    lines
                        [
                            for i in 1..4 do
                                $"#if S{i}\n#endif"
                            inMethod (repeat 60_000 "x!.Y();\n")
                        ]

                    "every combination of 16 symbols that give two",
                    repeat 10 ("#if " + String.Join("==", [ for i in 1..16 -> $"S{i}" ]) + "\n#endif\n")
                    // Far too many sets to try, so the time limit ends it.
                    "every combination of 32 symbols that give two",
                    repeat 10 ("#if " + String.Join("==", [ for i in 1..32 -> $"S{i}" ]) + "\n#endif\n")
                ] do
                testCase $"#if in a hostile file takes bounded time and memory: {name}"
                <| fun () -> expectBounded CSharpScan.scanText "src/A.cs" source |> ignore

            testCase "what the first parse found is kept when a later one is refused"
            <| fun () ->
                let deep = inMethod ("var x = " + String.replicate 3_000 "(" + "1;")

                let result =
                    CSharpScan.scan "src/A.cs" $"class A {{ int M() => x!; }}\n#if A\n{deep}\n#endif"

                Expect.isSome result.Skipped "not complete"
                Expect.hasLength result.Occurrences 1 "the first parse"

            testCase "what the first parse found is kept when the parser gives up on a later one"
            <| fun () ->
                // Roslyn gives up (CS8078) when little stack is left. How deep that is depends on how far
                // the JIT has optimized it: with the real stack of 256 MB, even 1 900 000 levels fit
                // once it is warm. With 16 MB, 200 000 levels are too many either way.
                let deep = inMethod ("var x = " + String.replicate 1_000_000 "!" + "a;")
                let source = $"class A {{ int M() => x!; }}\n#if A\n{deep}\n#endif"
                let found = ResizeArray<Model.Occurrence>()

                let result =
                    withStack 16 (fun () ->
                        CSharpScan.scanText "src/A.cs" source Threading.CancellationToken.None found.AddRange)

                Expect.stringContains (Option.defaultValue "" result.Skipped) "nested too deeply" "not complete"
                Expect.equal [ for o in found -> o.Location.StartLine ] [ 1 ] "the first parse"
        ]

/// One at a time: the random files take several times as long next to other tests, the next test
/// compares times, and the last one leaves a busy thread behind.
[<Tests>]
let sequencedTests =
    testSequenced
    <| testList
        "C# scans one at a time"
        [
            testCase "a random file is scanned as every set of symbols compiles it, or is an error"
            <| fun () ->
                let random = Random 1
                let scan = CSharpScan.scan "src/A.cs"

                let identify (o: Model.Occurrence) =
                    o.RuleId, o.Location.StartLine, o.Location.StartColumn, o.Snippet

                let mutable complete = 0
                let mutable compiled = 0

                let compiles source symbols =
                    let text = activeCSharp symbols source
                    CSharpSyntaxTree.ParseText(text).GetDiagnostics() |> Seq.isEmpty

                for _ in 1..1_500 do
                    let source = randomSource random

                    if (scan source).Skipped.IsNone then
                        complete <- complete + 1
                        compiled <- compiled + (allSymbolSets |> List.filter (compiles source) |> List.length)
                        expectEveryCombination identify scan activeCSharp allSymbolSets source

                // Otherwise the test would prove nothing.
                Expect.isGreaterThan complete 300 "files scanned completely"
                Expect.isGreaterThan compiled 1_000 "sets of symbols that compile"

            testCase "all parses of a file share one time limit"
            <| fun () ->
                let body = inClass (String.replicate 5_000 "int M() => x!.Y(1, 2);\n")

                let timeOf source =
                    let watch = Stopwatch.StartNew()
                    CSharpScan.scan "src/A.cs" source |> ignore
                    watch.Elapsed

                timeOf body |> ignore
                let one = max (timeOf body) (timeOf body)

                // Enough for a few parses whatever the machine, but not for the 32 that are needed.
                let directives = lines [ for i in 1..5 -> $"#if S{i}\n#endif\n" ]

                let result =
                    Scanning.scanWithin (4.0 * one) (CSharpScan.scanText "src/A.cs" (directives + body))

                Expect.isTrue result.TimedOut "timed out"
                Expect.isSome result.Skipped "reported"
                Expect.isNonEmpty result.Occurrences "what the first parse found is kept"

            testCase "a file that makes the parser run forever is given up on"
            <| fun () ->
                // Roslyn's time doubles with every level here: 20 levels take seconds, 200 never end.
                let source = inMethod ("var x = " + String.replicate 200 "a ? [" + "1;")
                let watch = Stopwatch.StartNew()
                let result = Scanning.scanWithin shortLimit (CSharpScan.scanText "src/A.cs" source)
                Expect.isSome result.Skipped "skipped reason"
                Expect.isTrue result.TimedOut "timed out"
                Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 10.0) "given up on"
        ]
