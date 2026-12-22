/// What is measured in C# code. The scores of the worked examples are those of the paper "Cognitive Complexity" by
/// G. Ann Campbell (SonarSource), counted by hand there.
module AgentGates.Gate.Tests.CSharpComplexityTests

open System.Threading
open Expecto
open AgentGates.Gate.CSharpComplexity

let private everything (_: Unit) = true

let private units (source: string) =
    (Expect.wantOk (measure CancellationToken.None everything source) "measured").Units

let private inClass (members: string) = $"class C\n{{\n{members}\n}}\n"

let private only (members: string) =
    match units (inClass members) with
    | [ found ] -> found
    | found -> failtest $"one unit expected, but there are {found.Length}"

let private body (statements: string) =
    only $"void M(int a, int b, bool c, bool d, bool e, bool f, object o) {{ {statements} }}"

let private paper =
    [
        "a method without branches", "int M() { return 1; }", 0
        "loops with a jump",
        """int SumOfPrimes(int max) {
            int total = 0;
            for (int i = 1; i <= max; ++i) {        // +1
                for (int j = 2; j < i; ++j) {       // +2
                    if (i % j == 0) {               // +3
                        goto next;                  // +1
                    }
                }
                total += i;
                next: ;
            }
            return total;
        }""",
        7
        "a switch",
        """string GetWords(int number) {
            switch (number) {                       // +1
                case 1: return "one";
                case 2: return "a couple";
                case 3: return "a few";
                default: return "lots";
            }
        }""",
        1
        "nesting and catch",
        """void MyMethod() {
            try {
                if (condition1) {                   // +1
                    for (int i = 0; i < 10; i++) {  // +2
                        while (condition2) { }      // +3
                    }
                }
            } catch (Exception) {                   // +1
                if (condition2) { }                 // +2
            }
        }""",
        9
        "a lambda",
        """void MyMethod2() {
            Action r = () => {
                if (condition1) { }                 // +2
            };
        }""",
        2
        "a longer one",
        """Symbol OverriddenSymbolFrom(ClassType classType) {
            if (classType.IsUnknown()) {                                            // +1
                return Unknown;
            }
            bool unknownFound = false;
            foreach (var symbol in classType.Members()) {                           // +1
                if (symbol.IsKind(Method) && !symbol.IsStatic()) {                  // +2, +1
                    if (CanOverride(symbol)) {                                      // +3
                        bool? overriding = CheckParameters(symbol, classType);
                        if (overriding == null) {                                   // +4
                            if (!unknownFound) {                                    // +5
                                unknownFound = true;
                            }
                        } else if (overriding.Value) {                              // +1
                            return symbol;
                        }
                    }
                }
            }
            if (unknownFound) {                                                     // +1
                return Unknown;
            }
            return null;
        }""",
        19
        "one with try and loops",
        """void AddVersion(Entry entry, Transaction txn) {
            var ti = persistit.Index;
            while (true) {                                                          // +1
                try {
                    lock (this) {
                        if (first != null) {                                        // +2
                            if (first.Version > entry.Version) {                    // +3
                                throw new RollbackException();
                            }
                            if (txn.IsActive) {                                     // +3
                                for (var e = first; e != null; e = e.Previous) {    // +4
                                    var depends = ti.Depends(e.Version, txn.Status, 0);
                                    if (depends == TimedOut) {                      // +5
                                        throw new RetryException(e.Version);
                                    }
                                    if (depends != 0 && depends != Aborted) {       // +5, +1
                                        throw new RollbackException();
                                    }
                                }
                            }
                        }
                        entry.Previous = first;
                        first = entry;
                        break;
                    }
                } catch (RetryException re) {                                       // +2
                    try {
                        var depends = ti.Depends(re.Version, txn.Status, Max);
                        if (depends != 0 && depends != Aborted) {                   // +3, +1
                            throw new RollbackException();
                        }
                    } catch (InterruptedException ie) {                             // +3
                        throw new OtherException(ie);
                    }
                } catch (InterruptedException ie) {                                 // +2
                    throw new OtherException(ie);
                }
            }
        }""",
        35
        "one with a chain of conditions",
        """string ToRegexp(string pattern, string separator) {
            var sb = new StringBuilder();
            int i = pattern.StartsWith("a") || pattern.StartsWith("b") ? 1 : 0;     // +1, +1
            while (i < pattern.Length) {                                            // +1
                var ch = pattern[i];
                if (Special.IndexOf(ch) != -1) {                                    // +2
                    sb.Append(ch);
                } else if (ch == '*') {                                             // +1
                    if (i + 1 < pattern.Length && pattern[i + 1] == '*') {          // +3, +1
                        if (i + 2 < pattern.Length && IsSlash(pattern[i + 2])) {    // +4, +1
                            i += 2;
                        } else {                                                    // +1
                            i += 1;
                        }
                    } else {                                                        // +1
                        sb.Append(separator);
                    }
                } else if (ch == '?') {                                             // +1
                    sb.Append(separator);
                } else if (IsSlash(ch)) {                                           // +1
                    sb.Append(separator);
                } else {                                                            // +1
                    sb.Append(ch);
                }
                i++;
            }
            return sb.ToString();
        }""",
        20
    ]

let private statements =
    [
        "else if and else count once, without nesting", "if (c) { } else if (d) { } else { }", 3
        "what is in an else is nested", "if (c) { } else { if (d) { } }", 4
        "a sequence of one operator", "o = c && d && e;", 1
        "operators that change", "o = c && d && e || f || c && d;", 3
        "a negated group is a sequence of its own", "o = c && !(d && e);", 2
        "a group with the same operator is not", "o = c && (d && e);", 1
        "conditions in patterns", "o = o is > 1 and < 5 or 7;", 2
        "a conditional expression", "o = c ? (d ? 1 : 2) : 3;", 3
        "a switch expression, with a condition in it", "o = a switch { 1 => c ? 1 : 2, _ => 0 };", 3
        "do and while", "do { while (c) { } } while (d);", 3
        "goto case", "switch (a) { case 1: goto case 2; case 2: break; }", 2
        "a local function adds nesting only", "void L() { if (c) { } }", 2
        "null operators are free", "o = o?.ToString() ?? \"\";", 0
        "using, lock and finally are free", "lock (o) { using (o) { try { } finally { if (c) { } } } }", 1
    ]

[<Tests>]
let tests =
    testList
        "C# complexity"
        [
            for name, source, expected in paper do
                testCase $"from the paper: {name}"
                <| fun () -> Expect.equal (only source).Complexity expected source

            for name, source, expected in statements do
                testCase name <| fun () -> Expect.equal (body source).Complexity expected source

            testCase "a call of itself counts once"
            <| fun () ->
                for source, expected in
                    [
                        "int M(int n) => M(n - 1) + this.M(n - 2);", 1
                        "int M(int n) => M(n, 1);", 0
                        "int M(int n) => other.M(n);", 0
                    ] do
                    Expect.equal (only source).Complexity expected source

            testCase "the parts say what counts, with lines"
            <| fun () ->
                let found = only "void M(bool c, bool d) {\nif (c && d) {\nwhile (c) { }\n}\n}"
                Expect.equal found.Parts [ "if", 1, 4; "&&", 1, 4; "while", 2, 5 ] "in the order of the code"

            testCase "units and their names"
            <| fun () ->
                let source =
                    "namespace N;\n\nclass C<T>\n{\n    C() { }\n    ~C() { }\n    int P { get { return 1; } set { } }\n    int Q => 1;\n    int A { get; set; }\n"
                    + "    int this[int i] => i;\n    System.Func<int> F = () => 1;\n    public static C<T> operator +(C<T> a, C<T> b) => a;\n"
                    + "    void I.M() { }\n    struct S { void M() { void L() { } } }\n    abstract void None();\n}\n"

                Expect.equal
                    (units source |> List.map (fun u -> u.Name, u.Line))
                    [
                        "C.C", 5
                        "C.~C", 6
                        "C.P.get", 7
                        "C.P.set", 7
                        "C.Q.get", 8
                        "C.this[]", 10
                        "C.this[].get", 10
                        "C.F", 11
                        "C.operator +", 12
                        "C.M", 13
                        "C.S.M", 14
                        "C.None", 15
                    ]
                    "all with code or parameters"

            testCase "code in other places is measured, once"
            <| fun () ->
                let measured source =
                    units source |> List.map (fun u -> u.Name, u.Complexity, u.Parameters)

                for source, expected in
                    [
                        "class C { int this[int a, int b] { get => c ? 1 : 0; set { } } }",
                        [ "C.this[]", 0, 2; "C.this[].get", 1, 0; "C.this[].set", 0, 0 ]
                        "class C { int P { get; set { if (value > 0) field = value; } } = c ? 1 : 2; }",
                        [ "C.P", 1, 0; "C.P.set", 1, 0 ]
                        "class C { event Action E = () => { if (c) { } }; }", [ "C.E", 2, 0 ]
                        "class D(int a) : B(a > 0 && a < 9 ? 1 : 2);", [ "D.D", 2, 1 ]
                        "record D(int A) : B(A > 0 ? 1 : 2);", [ "D.D", 1, 0 ]
                        "partial class C { partial void M(int a, int b); partial void M(int a, int b) { } }",
                        [ "C.M", 0, 2 ]
                        "static class C { extension(string s) { bool M() => s == null || c; } }", [ "C.M", 1, 0 ]
                    ] do
                    Expect.equal (measured source) expected source

            testCase "a property keeps its name when its form changes"
            <| fun () ->
                let names source = units source |> List.map _.Name
                Expect.equal (names "class C { int Q => 1; }") (names "class C { int Q { get => 1; } }") "a property"

                Expect.equal
                    (names "class C { int this[int i] => 1; }")
                    (names "class C { int this[int i] { get => 1; } }")
                    "an indexer"

            testCase "a name has only names in it, and an end"
            <| fun () ->
                let name =
                    (only "public static implicit operator List<int /* text */>(C c) => null;").Name

                Expect.equal name "C.implicit operator List<int>" "no comment"
                let long = String.replicate 5000 "a"
                let found = units $"class {long} {{ class {long} {{ void {long}() {{ }} }} }}"
                Expect.isLessThan found.Head.Name.Length 1000 "short"

            testCase "every branch of a condition for the compiler"
            <| fun () ->
                let source condition =
                    $"class C {{\n#if {condition}\nvoid A() {{ if (c) {{ }} }}\n#else\nvoid B() {{ if (c) {{ }} if (d) {{ }} }}\n#endif\nvoid D() {{\n#if X\nif (c) {{ }}\n#endif\n}} }}"

                for condition in
                    [
                        "NET10_0_OR_GREATER"
                        "!DEBUG"
                        "A && !B"
                        "A || B"
                        "false || A"
                        "A && B && !D"
                    ] do
                    Expect.equal
                        (units (source condition) |> List.map (fun u -> u.Name, u.Complexity))
                        [ "C.A", 1; "C.B", 2; "C.D", 1 ]
                        condition

            testCase "a program has one unit, whatever its first statement is"
            <| fun () ->
                let found =
                    units "#if DEBUG\nSetup();\n#endif\nif (c) { }\n#if !DEBUG\nif (c) { if (d) { } }\n#endif\n"

                Expect.equal (found |> List.map (fun u -> u.Name, u.Complexity)) [ "<top-level>", 4 ] "the worst"

            testCase "a file with too many symbols is an error"
            <| fun () ->
                let source count =
                    List.init count (fun i -> $"#if S{i}\n#endif\n") |> String.concat ""

                Expect.isEmpty (units (source 25)) "as many as there may be"
                Expect.isError (measure CancellationToken.None everything (source 26)) "one more"

            testCase "a symbol that only another version of the file shows"
            <| fun () ->
                let source =
                    "class C {\n#if !NET\n/*\n#endif\n#if NET10_0\nvoid A() { if (c) { } }\n#endif\n#if !NET\n*/\n#endif\n}"

                Expect.equal (units source |> List.map (fun u -> u.Name, u.Complexity)) [ "C.A", 1 ] "measured"

            testCase "a file with too many functions above a limit is an error"
            <| fun () ->
                let source count =
                    let methods = List.init count (fun i -> $"void M{i}() {{ }}\n") |> String.concat ""
                    $"#if A || B\n#endif\nclass C {{ {methods} }}"

                Expect.hasLength (units (source 2000)) 2000 "as many as there may be, in several versions"
                Expect.isError (measure CancellationToken.None everything (source 2001)) "one more"
                Expect.isOk (measure CancellationToken.None (fun _ -> false) (source 2001)) "those below do not count"

            testCase "only the units that somebody wants are kept"
            <| fun () ->
                let source = "class C {\n#if A\nint x;\n#endif\nvoid M(int a) { } void N() { } }"

                let found =
                    Expect.wantOk (measure CancellationToken.None (fun u -> u.Parameters > 0) source) "measured"

                Expect.equal (found.Units |> List.map _.Name) [ "C.M" ] "one"

            testCase "the parts of a sum are in the order of the code"
            <| fun () ->
                let found =
                    only "void M(bool c, bool d) {\nx = (c ? 1 : 0)\n+ (d && c ? 1 : 0)\n+ 1;\n}"

                Expect.equal (found.Parts |> List.map (fun (_, _, line) -> line)) [ 4; 5; 5 ] "lines"

            testCase "a file that a tool wrote, as the compiler sees it"
            <| fun () ->
                for source, expected in
                    [
                        "// <auto-generated/>\nclass C { }", true
                        "/* <autogenerated> */ class C { }", true
                        "#pragma warning disable\n#nullable enable\n// text <auto-generated>\nclass C { }", true
                        "class C { }\n// <auto-generated/>", false
                    ] do
                    let measured =
                        Expect.wantOk (measure CancellationToken.None everything source) source

                    Expect.equal measured.IsGenerated expected source

            testCase "a file that takes too much is an error"
            <| fun () ->
                use stopped = new CancellationTokenSource()
                stopped.Cancel()
                Expect.isError (measure stopped.Token everything "class C { }") "time"
                let name = String.replicate 500_000 "a"
                let fields = List.init 50_000 (fun i -> $"int a{i}=1;") |> String.concat ""
                let source = $"class {name} {{ {fields} }}"

                let found =
                    Expect.wantOk (measure CancellationToken.None (fun u -> u.Name.EndsWith ".a7") source) "measured"

                Expect.hasLength found.Units 1 "a long name and many fields"

            testCase "statements at the top of a program are one unit"
            <| fun () ->
                match
                    units
                        "using System;\n\nif (args.Length > 0) { }\nif (args.Length > 1) { }\nvoid L() { }\nclass C { void M() { } }\n"
                with
                | [ top; other ] ->
                    Expect.equal (top.Name, top.Line, top.Complexity, top.Length) ("<top-level>", 3, 2, 3) "the program"
                    Expect.equal other.Name "C.M" "the class"
                | found -> failtest $"{found.Length} units"

            testCase "nesting of control flow"
            <| fun () ->
                for source, expected in
                    [
                        "", 0
                        "if (c) { } else if (d) { } else { }", 1
                        "if (c) { foreach (var x in o) { switch (a) { case 1: while (d) { } break; } } }", 4
                        "try { if (c) { } } catch { }", 1
                        "Action r = () => { if (c) { } };", 1
                        "o = c ? 1 : 2;", 0
                    ] do
                    Expect.equal (body source).Nesting expected source

            testCase "parameters"
            <| fun () ->
                for source, expected in
                    [
                        "void M(int a, int b) { }", 2
                        "static void M(this int a, int b) { }", 2
                        "override void M(int a, int b) { }", 0
                        "void I.M(int a, int b) { }", 0
                        "static extern void M(int a, int b);", 0
                    ] do
                    Expect.equal (only source).Parameters expected source

                let named source =
                    units source |> List.map (fun u -> u.Name, u.Parameters)

                Expect.equal (named "class C(int a, int b) { }") [ "C.C", 2 ] "a primary constructor"
                Expect.equal (named "record R(int A, int B);") [] "a record is data"

            testCase "the length is that of the lines with code"
            <| fun () ->
                let source =
                    "/// text\n[A]\nvoid M()\n{\n\n    // text\n    var x = 1; // text\n    /* a\n       b */\n    var y = @\"1\n2\n3\";\n}"

                Expect.equal (only source).Length 8 "with the attribute and the braces"

            testCase "code that is nested too deeply is an error, not a crash"
            <| fun () ->
                let deep opening closing =
                    inClass (
                        "void M() { "
                        + String.replicate 20000 opening
                        + String.replicate 20000 closing
                        + " }"
                    )

                for source in [ deep "if (c) { " "}"; deep "f(" ")" ] do
                    Expect.isError (measure CancellationToken.None everything source) "said"

                let long = String.replicate 20000 "a && b || " + "c"
                Expect.equal (body $"o = {long};").Complexity 40000 "a long condition is not deep"
                let sum = String.replicate 20000 "a + " + "b"
                Expect.equal (body $"a = {sum};").Complexity 0 "neither is a long sum"
        ]
