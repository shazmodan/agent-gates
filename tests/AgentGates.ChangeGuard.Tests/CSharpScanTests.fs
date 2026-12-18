module AgentGates.ChangeGuard.Tests.CSharpScanTests

open System
open System.Diagnostics
open Expecto
open AgentGates.ChangeGuard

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

            testSequenced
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

/// Expensive inputs run one at a time. The last one leaves a busy thread behind, so it must stay last.
[<Tests>]
let expensiveTests =
    testSequenced
    <| testList
        "C# scan limits"
        [
            testCase "very deep expressions finish quickly"
            <| fun () ->
                // Postfix operators nest one syntax level each, without the parser's recursion limit.
                let source = inMethod ("var x = a" + String.replicate 100_000 "!" + ";")
                let watch = Stopwatch.StartNew()
                let found = scanFor "CG010" source
                Expect.equal found.Length 100_000 "every operator"
                Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 20.0) "linear time"

            testCase "nesting just under the limit is parsed without a crash"
            <| fun () ->
                for opening in [ "("; "A<"; "["; "{"; "(int, (" ] do
                    let levels =
                        1_900 / (opening |> Seq.filter (fun c -> "(<[{".Contains c) |> Seq.length)

                    CSharpScan.scan "src/A.cs" (inMethod ("var x = " + String.replicate levels opening + "1;"))
                    |> ignore

            testCase "a file that makes the parser run forever is given up on"
            <| fun () ->
                // Roslyn's time doubles with every level here: 20 levels take seconds, 200 never end.
                let source = inMethod ("var x = " + String.replicate 200 "a ? [" + "1;")
                Expect.isSome (CSharpScan.scan "src/A.cs" source).Skipped "skipped reason"
        ]
