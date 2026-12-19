/// CG030–CG036 on source text, without git.
module AgentGates.ChangeGuard.Tests.TestRuleTests

open System
open Expecto
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.ChangeGuard
open AgentGates.ChangeGuard.Model

/// A file before and after the change; None where it does not exist.
type private Version =
    {
        OldPath: string
        Path: string
        Before: string option
        After: string option
    }

let private file path before after =
    {
        OldPath = path
        Path = path
        Before = before
        After = after
    }

let private edited path before after = file path (Some before) (Some after)

let private changeSet (settings: Settings.Settings) (files: Version list) : ChangeSet =
    let options =
        Settings.prepare
            settings
            (files |> List.choose (fun f -> f.Before |> Option.map (fun _ -> f.OldPath)))
            (files |> List.choose (fun f -> f.After |> Option.map (fun _ -> f.Path)))

    let isCode (path: string) =
        path.EndsWith ".cs" || path.EndsWith ".fs"

    let scan (options: Settings.ScanOptions) path text =
        match text, Rules.scannerFor options path with
        | Some text, Some scanner -> scanner path text
        | _ -> emptyScan

    { emptyChangeSet settings with
        Files =
            [
                for f in files do
                    let status =
                        match f.Before, f.After with
                        | None, _ -> Diff.Added
                        | _, None -> Diff.Deleted
                        | _ when f.OldPath <> f.Path -> Diff.Renamed f.OldPath
                        | _ -> Diff.Modified

                    {
                        Change =
                            {
                                Path = f.Path
                                Status = status
                                AddedLines = set [ 1..1000 ]
                                RemovedLines = Set.empty
                                IsBinary = false
                            }
                        Base = scan (options.Base f.OldPath) f.OldPath f.Before
                        Head = scan (options.Head f.Path) f.Path f.After
                        IsTestFile = (options.Base f.OldPath).IsTestFile
                        NotRun =
                            if
                                isCode f.OldPath
                                && isCode f.Path
                                && f.After.IsSome
                                && (options.Base f.OldPath).IsInProject
                                && not (options.Head f.Path).IsInProject
                            then
                                Some "it is not below a project"
                            else
                                None
                    }
            ]
    }

/// Only the rules about tests: others may react to the sources as well.
let private evaluateWith settings files =
    changeSet settings files
    |> Rules.evaluate
    |> List.filter (fun f -> f.RuleId = "CG000" || f.RuleId.StartsWith "CG03")

let private evaluate = evaluateWith Settings.defaults

let private ids (findings: Finding list) =
    findings |> List.map (fun f -> f.RuleId) |> List.sort

let private messages (findings: Finding list) =
    findings |> List.map (fun f -> f.Message) |> String.concat "\n"

/// A C# test class with these members.
let private cs (members: string) =
    "namespace N;\npublic class C\n{\n" + members + "\n}\n"

/// A C# test with these statements.
let private fact (name: string) (body: string) =
    "[Fact]\npublic void " + name + "()\n{\n" + body + "\n}\n"

/// An F# file whose body is a list of Expecto tests.
let private fs (tests: string list) =
    "module M.Tests\nopen Expecto\n[<Tests>]\nlet all =\n  testList \"all\" [\n"
    + (tests |> List.map (fun t -> "    " + t + "\n") |> String.concat "")
    + "  ]\n"

let private ok = "Expect.equal 1 1 \"\""

let private case name =
    $"testCase \"{name}\" <| fun () -> {ok}"

let private a = "Assert.Equal(1, x);"
let private csPath = "tests/C.cs"
let private fsPath = "tests/T.fs"

/// One test per change of a file: the rules that report it.
let private cases name path (items: (string * string * string * string list) list) =
    testList
        name
        [
            for name, before, after, expected in items do
                testCase name
                <| fun () ->
                    let found = evaluate [ edited path before after ]
                    Expect.equal (ids found) expected (messages found)
        ]

let private inCs items =
    items |> List.map (fun (n, b, a, e) -> n, cs b, cs a, e)

let private inFs items =
    items |> List.map (fun (n, b, a, e) -> n, fs b, fs a, e)

[<Tests>]
let acceptanceTests =
    testList
        "Test integrity: plan M4 acceptance"
        [
            testCase "a renamed test is CG030 for the old name, and a new test without CG036"
            <| fun () ->
                for path, before, after, name in
                    [
                        csPath, cs (fact "Old" a), cs (fact "New" a), "N.C.Old"
                        fsPath, fs [ case "old" ], fs [ case "new" ], "M.Tests.\"old\""
                    ] do
                    let f = evaluate [ edited path before after ] |> List.exactlyOne
                    Expect.equal (f.RuleId, f.Severity) ("CG030", Severity.Error) "rule"
                    Expect.stringContains f.Message $"test removed: {name}" "the old name"
                    Expect.equal f.Location (Some(fileLocation path)) "file"

            testCase "a test moved to another changed file is not CG030"
            <| fun () ->
                let moved, other = fact "Moved" a, fact "Other" a

                evaluate
                    [
                        edited "tests/A.cs" (cs (moved + other)) (cs other)
                        edited "tests/B.cs" "namespace N; public partial class C { }" (cs moved)
                    ]
                |> fun found -> Expect.isEmpty found (messages found)

            testCase "a test moved to another file with its own module is not CG030"
            <| fun () ->
                // Two F# files cannot have the same module, so the identity always changes.
                let other = (fs [ case "moved" ]).Replace("M.Tests", "M.Other")

                let found =
                    evaluate
                        [
                            edited "tests/A.fs" (fs [ case "moved"; case "b" ]) (fs [ case "b" ])
                            file "tests/B.fs" None (Some other)
                        ]

                Expect.isEmpty found (messages found)

            testCase "[Fact] -> [Fact(Skip = \"flaky\")] is CG031"
            <| fun () ->
                let before = cs (fact "T" a)
                let after = before.Replace("[Fact]", "[Fact(Skip = \"flaky\")]")
                let f = evaluate [ edited csPath before after ] |> List.exactlyOne
                let l = Option.get f.Location
                Expect.equal (f.RuleId, f.Severity) ("CG031", Severity.Error) "rule"
                Expect.equal (l.StartLine, l.StartColumn) (4, 2) "at the attribute"
                Expect.stringContains f.Message "N.C.T" "names the test"

            testCase "testCase -> ptestCase is CG031, and testCase -> ftestCase is CG032"
            <| fun () ->
                for prefix, rule in [ "p", "CG031"; "f", "CG032" ] do
                    let f =
                        evaluate [ edited fsPath (fs [ case "a" ]) (fs [ prefix + case "a" ]) ]
                        |> List.exactlyOne

                    Expect.equal (f.RuleId, f.Severity) (rule, Severity.Error) "rule"
                    Expect.equal (Option.get f.Location).StartLine 6 "line"

            testCase "3 Assert.Equal -> 1 is CG033"
            <| fun () ->
                let f =
                    evaluate [ edited csPath (cs (fact "T" (a + a + a))) (cs (fact "T" a)) ]
                    |> List.exactlyOne

                Expect.equal (f.RuleId, f.Severity) ("CG033", Severity.Warning) "rule"
                Expect.stringContains f.Message "3 -> 1" "counts"

            testCase "3 Assert.Equal -> 0 is CG035, and not also CG033"
            <| fun () ->
                let f =
                    evaluate [ edited csPath (cs (fact "T" (a + a + a))) (cs (fact "T" "")) ]
                    |> List.exactlyOne

                Expect.equal (f.RuleId, f.Severity) ("CG035", Severity.Error) "rule"

            testCase "a deleted test file is CG034 plus CG030 for each test"
            <| fun () ->
                let found = evaluate [ file csPath (Some(cs (fact "A" a + fact "B" a))) None ]

                Expect.equal (ids found) [ "CG030"; "CG030"; "CG034" ] "rules"
                Expect.stringContains (messages found) "test file deleted with 2 tests" "groups them"

            testCase "names built with $\"…{x}\" are matched by their literal parts"
            <| fun () ->
                let test name = $"testCase ({name}) <| fun () -> {ok}"

                let name text = fs [ test text ]

                for before, after in
                    [
                        "$\"adds {x} to y\"", "$\"adds {other.Name} to y\""
                        "$\"adds %d{x} to y\"", "sprintf \"adds %i to y\" z"
                        "$\"adds {x} to y\"", "\"adds \" + string x + \" to y\""
                    ] do
                    let found = evaluate [ edited fsPath (name before) (name after) ]
                    Expect.isEmpty found (messages found)

                let found =
                    evaluate [ edited fsPath (name "$\"adds {x} to y\"") (name "$\"adds {x} to z\"") ]

                Expect.equal (ids found) [ "CG030" ] "another literal part"
                Expect.stringContains (messages found) "M.Tests.\"adds * to y\"" "the limitation shows in the name"
        ]

[<Tests>]
let removalTests =
    testList
        "Test integrity: removed tests"
        [
            cases
                "C#"
                csPath
                (inCs
                    [
                        "nothing changed but the layout", fact "T" a, fact "T" ("  " + a + " // why"), []
                        "only the attribute is removed", fact "T" a, "public void T() { " + a + " }", [ "CG030" ]
                        "the test is commented out", fact "T" a, "/*\n" + fact "T" a + "*/", [ "CG030" ]
                        "the test is in a string", fact "T" a, "string s = @\"" + fact "T" a + "\";", [ "CG030" ]
                        "the test is in #if false", fact "T" a, "#if false\n" + fact "T" a + "#endif", [ "CG030" ]
                        "one of two overloads is removed",
                        fact "T" a + "[Theory] public void T(int i) { " + a + "}",
                        fact "T" a,
                        [ "CG030" ]
                        "an overload becomes a copy of the other",
                        fact "T" a + "[Theory] public void T(int i) { " + a + a + "}",
                        fact "T" a + "[Theory] public void T(int i) { " + a + "}",
                        [ "CG033" ]
                        "a test becomes a local function",
                        fact "T" a,
                        "void Other() { [Fact] void T() { " + a + " } }",
                        [ "CG030" ]
                        "a test moves into a nested class of the same name",
                        fact "T" a,
                        "class C { " + fact "T" "" + " }",
                        [ "CG030"; "CG036" ]
                        "a test moves into an interface",
                        "public class D { " + fact "T" a + " }",
                        "public interface D { " + fact "T" a + " }",
                        [ "CG030" ]
                    ])

            cases
                "C# attributes"
                csPath
                (inCs
                    [
                        for attribute in
                            [
                                "Fact"
                                "Theory"
                                "Test"
                                "TestCase(1)"
                                "TestCase<int>(1)"
                                "TestCaseSource(nameof(X))"
                                "TestMethod"
                                "DataTestMethod"
                                "FactAttribute"
                                "Xunit.Fact"
                                "global::Xunit.FactAttribute"
                                "Trait(\"a\", \"b\"), Fact"
                                "method: Fact"
                            ] do
                            attribute, $"[{attribute}] public void T() {{ {a} }}", "", [ "CG030" ]

                        "not a test", $"[Obsolete] public void T() {{ {a} }}", "", []
                        "another target", $"[return: Fact] public void T() {{ {a} }}", "", []
                    ])

            testCase "C# aliases are looked up"
            <| fun () ->
                let test alias attribute =
                    $"using {alias};\n" + cs $"[{attribute}] public void T() {{ {a} }}"

                let none = "using X;\n" + cs ""

                for alias, attribute in
                    [
                        "F = Xunit.FactAttribute", "F"
                        "FAttribute = global::Xunit.FactAttribute", "F"
                        "X = Xunit", "X.Fact"
                        "X = Xunit", "X::Fact"
                    ] do
                    let found = evaluate [ edited csPath (test alias attribute) none ]
                    Expect.equal (ids found) [ "CG030" ] alias

                // `[Fact]` is still there, but is another attribute now.
                let found =
                    evaluate
                        [
                            edited csPath (test "X = Xunit" "Fact") (test "Fact = My.DoesNothing" "Fact")
                        ]

                Expect.equal (ids found) [ "CG030" ] "the alias hides the attribute"

            cases
                "F#"
                fsPath
                (inFs
                    [
                        "nothing changed but the layout", [ case "a" ], [ case "a" + " // why" ], []
                        "one of two with the same name", [ case "a"; case "a" ], [ case "a" ], [ "CG030" ]
                        "commented out", [ case "a" ], [ "(* " + case "a" + " *)" ], [ "CG030" ]
                        "in a string", [ case "a" ], [ "\"\"\"" + case "a" + "\"\"\"" ], [ "CG030" ]
                        "in a quotation", [ case "a" ], [ "q <@ " + case "a" + " @>" ], [ "CG030" ]
                        "inside another test",
                        [ case "a"; case "b" ],
                        [
                            $"testCase \"b\" <| fun () -> {ok}; testCase \"a\" (fun () -> {ok}) |> ignore"
                        ],
                        [ "CG030" ]
                        "on a function of another module", [ case "a" ], [ "My." + case "a" ], [ "CG030" ]
                    ])

            cases
                "F# forms"
                fsPath
                (inFs
                    [
                        for test in
                            [
                                $"testCase \"a\" (fun () -> {ok})"
                                $"testCase \"a\" <| fun () -> {ok}"
                                $"(fun () -> {ok}) |> testCase \"a\""
                                $"Expecto.Tests.testCase \"a\" (fun () -> {ok})"
                                $"Tests.testCase \"a\" (fun () -> {ok})"
                                $"testCaseAsync \"a\" (async {{ {ok} }})"
                                $"testCaseTask \"a\" (fun () -> task {{ {ok} }})"
                                $"testProperty \"a\" <| fun x -> {ok}"
                                $"testPropertyWithConfig config \"a\" <| fun x -> {ok}"
                                $"testTheory \"a\" [ 1; 2 ] <| fun x -> {ok}"
                                $"test \"a\" {{ {ok} }}"
                                $"testAsync \"a\" {{ {ok} }}"
                                $"testTask \"a\" {{ {ok} }}"
                                $"testSequenced (testList \"in\" [ testCase \"a\" <| fun () -> {ok} ])"
                            ] do
                            test, [ test ], [], [ "CG030" ]
                    ])

            testCase "a module abbreviation for Expecto is looked up"
            <| fun () ->
                let source test =
                    "module M\nmodule T = Expecto.Tests\nmodule E = Expecto.Expect\nlet x = " + test

                let test body =
                    source $"T.testCase \"a\" <| fun () -> {body}"

                let found = evaluate [ edited fsPath (test "E.equal 1 1 \"\"") (source "1") ]
                Expect.equal (ids found) [ "CG030" ] "test"

                let found = evaluate [ edited fsPath (test "E.equal 1 1 \"\"") (test "()") ]
                Expect.equal (ids found) [ "CG035" ] "assertion"

            cases
                "F# attributes"
                fsPath
                [
                    for before in
                        [
                            "[<Fact>]\nlet ``a b`` () = Assert.True true"
                            "[<Xunit.FactAttribute>]\nlet ``a b`` () = Assert.True true"
                            "type C() =\n    [<Test>]\n    member _.``a b``() = Assert.That(1, Is.One)"
                            "type F = Xunit.FactAttribute\n[<F>]\nlet ``a b`` () = Assert.True true"
                        ] do
                        before, "module M\n" + before, "module M\n", [ "CG030" ]
                ]

            testCase "tests with computed names are counted"
            <| fun () ->
                let test body = $"testCase name <| fun () -> {body}"

                let found =
                    evaluate [ edited fsPath (fs [ test ok; test (ok + "; " + ok) ]) (fs [ test ok ]) ]

                Expect.equal (ids found) [ "CG030" ] "one is gone"

            testCase "removing one of two tests with the same identity in two projects is noticed"
            <| fun () ->
                let source = cs (fact "T" a)

                let found =
                    evaluate
                        [
                            edited "tests/One/C.cs" source (cs "")
                            edited "tests/Two/C.cs" source (source + "// touched")
                        ]

                Expect.equal (ids found) [ "CG030" ] (messages found)

            testCase "a copy outside of the test projects does not stand for a test"
            <| fun () ->
                let source = cs (fact "T" a)

                for path, expected in
                    [
                        "src/C.cs", [ "CG000"; "CG030" ]
                        "tests.old/C.cs", [ "CG000"; "CG030" ]
                        "tests/C.txt", [ "CG030" ]
                    ] do
                    let found = evaluate [ edited csPath source (cs ""); file path None (Some source) ]
                    Expect.equal (ids found) expected path

            testCase "moving a test file out of the test projects removes its tests"
            <| fun () ->
                let source = cs (fact "T" a)

                let found =
                    evaluate
                        [
                            {
                                OldPath = csPath
                                Path = "src/C.cs"
                                Before = Some source
                                After = Some source
                            }
                        ]

                Expect.equal (ids found) [ "CG000"; "CG030" ] (messages found)

            testCase "renaming a test file so that it is not compiled is like deleting it"
            <| fun () ->
                let contents (path: string) =
                    if path.EndsWith ".csproj" then
                        "<Project />"
                    else
                        cs (fact "T" a)

                for oldPath, path, expected in
                    [
                        csPath, "tests/C.cs.txt", [ "CG030"; "CG034" ]
                        "tests/T/T.csproj", "tests/T/T.csproj.bak", [ "CG034" ]
                        "tests/data.json", "tests/data.txt", []
                        csPath, "tests/D.cs", []
                    ] do
                    let found =
                        evaluate
                            [
                                {
                                    OldPath = oldPath
                                    Path = path
                                    Before = Some(contents oldPath)
                                    After = Some(contents oldPath)
                                }
                            ]

                    Expect.equal (ids found) expected path

            testCase "a test file that cannot be parsed any more loses its tests"
            <| fun () ->
                let found = evaluate [ edited fsPath (fs [ case "a" ]) (fs [ "testCase (" ]) ]
                // The syntax error is only a note, because an older SDK could accept the file.
                Expect.equal (ids found) [ "CG000"; "CG030" ] "both"
        ]

[<Tests>]
let skipTests =
    let classOf attribute =
        attribute + "\npublic class D { " + fact "T" a + fact "U" a + " }"

    testList
        "Test integrity: skipped and focused tests"
        [
            cases
                "C#"
                csPath
                (inCs
                    [
                        let skipped attribute =
                            $"[{attribute}] public void T() {{ {a} }}"

                        for attribute in
                            [
                                "Fact(Skip = Reason)"
                                "Fact(DisplayName = \"x\", Skip = \"x\")"
                                "Theory, InlineData(1, Skip = \"x\")"
                                "Test, Ignore(\"x\")"
                                "Test][Ignore"
                                "Test, NUnit.Framework.IgnoreAttribute"
                                "Test, Explicit"
                                "TestCase(1, Ignore = \"x\")"
                                "TestCase(1, Explicit = true)"
                            ] do
                            attribute, skipped "Fact", skipped attribute, [ "CG031" ]
                            attribute + " on a new test", "", skipped attribute, [ "CG031" ]
                            attribute + " as before", skipped attribute, skipped attribute + "//", []

                        "another reason", skipped "Fact(Skip = \"a\")", skipped "Fact(Skip = \"b\")", []
                        "no reason", skipped "Fact", skipped "Fact(Skip = null)", []
                        "not skipped any more", skipped "Fact(Skip = \"a\")", skipped "Fact", []
                        "one finding for a class", classOf "", classOf "[Ignore]", [ "CG031" ]

                        "a class without tests of its own",
                        "class D : Base { }",
                        "[Ignore] class D : Base { }",
                        [ "CG031" ]

                        "Assert.Skip", fact "T" a, fact "T" ("Assert.Skip(\"x\");" + a), [ "CG031" ]

                        "Assert.Skip is not an assertion",
                        fact "T" a,
                        fact "T" "Xunit.Assert.Skip(\"x\");",
                        [ "CG031"; "CG035" ]

                        "Assert.Skip in a helper", "void H() { }", "void H() { Assert.Skip(\"x\"); }", [ "CG031" ]

                        "a removed test leaves a skipped one",
                        fact "T" a + "[Theory] public void T(int i) { " + a + "}",
                        skipped "Theory(Skip = \"x\")",
                        [ "CG030"; "CG031" ]

                        "a test moves into a class that is skipped",
                        fact "T" a + "[Ignore] class D { }",
                        "[Ignore] class D { " + fact "T" a + " }",
                        [ "CG030"; "CG031" ]
                    ])

            testCase "[assembly: Ignore]"
            <| fun () ->
                let source = cs (fact "T" a)
                let found = evaluate [ edited csPath source ("[assembly: Ignore]\n" + source) ]
                Expect.equal (ids found) [ "CG031" ] "reported"

            testCase "a skipped test that moves stays as it was"
            <| fun () ->
                let found =
                    evaluate
                        [
                            edited "tests/A.fs" (fs [ "p" + case "a"; case "b" ]) (fs [ case "b" ])
                            file "tests/B.fs" None (Some((fs [ "p" + case "a" ]).Replace("M.Tests", "M.Other")))
                        ]

                Expect.isEmpty found (messages found)

            cases
                "F#"
                fsPath
                (inFs
                    [
                        let b = case "b"

                        for form in
                            [
                                $"testCase \"a\" <| fun () -> {ok}"
                                $"testCaseAsync \"a\" (async {{ {ok} }})"
                                $"testProperty \"a\" <| fun x -> {ok}"
                                $"testPropertyWithConfig config \"a\" <| fun x -> {ok}"
                                $"testTheory \"a\" [ 1 ] <| fun x -> {ok}"
                                $"test \"a\" {{ {ok} }}"
                                $"testTask \"a\" {{ {ok} }}"
                                $"testList \"a\" [ {b} ]"
                                "testList \"a\" testsFromElsewhere"
                                "testList \"a\" <| makeTests ()"
                            ] do
                            "p" + form, [ form ], [ "p" + form ], [ "CG031" ]
                            "f" + form, [ form ], [ "f" + form ], [ "CG032" ]

                        "focused with a seed",
                        [ $"testProperty \"a\" (fun x -> {ok})" ],
                        [ $"etestProperty seed \"a\" (fun x -> {ok})" ],
                        [ "CG032" ]

                        "a new pending test", [], [ "p" + case "a" ], [ "CG031" ]
                        "qualified", [ case "a" ], [ "Tests.p" + case "a" ], [ "CG031" ]
                        "still pending", [ "p" + case "a" ], [ "  p" + case "a" ], []

                        "a test moves into a pending list",
                        [ case "a"; "ptestList \"p\" []" ],
                        [ "ptestList \"p\" [ " + case "a" + " ]" ],
                        [ "CG031" ]

                        "skiptest", [ case "a" ], [ $"testCase \"a\" <| fun () -> skiptest \"x\"; {ok}" ], [ "CG031" ]

                        "Tests.skiptestf",
                        [ case "a" ],
                        [ $"testCase \"a\" <| fun () -> Tests.skiptestf \"%%d\" 1; {ok}" ],
                        [ "CG031" ]
                    ])

            cases
                "F# attributes"
                fsPath
                [
                    let test attribute =
                        $"module M\n[<{attribute}>]\nlet a () = Assert.True true"

                    "Skip", test "Fact", test "Fact(Skip = \"x\")", [ "CG031" ]
                    "Ignore", test "Test", test "Test; Ignore(\"x\")", [ "CG031" ]
                    "Skip = null", test "Fact", test "Fact(Skip = null)", []
                    "PTests", fs [ case "a" ], (fs [ case "a" ]).Replace("<Tests>", "<PTests>"), [ "CG031" ]
                    "FTests", fs [ case "a" ], (fs [ case "a" ]).Replace("<Tests>", "<FTests>"), [ "CG032" ]

                    "Ignore on the assembly",
                    test "Test",
                    (test "Test").Replace("module M\n", "module M\n[<assembly: Ignore>]\ndo ()\n"),
                    [ "CG031" ]

                    "Ignore on a module",
                    "module N\nmodule M =\n  [<Test>]\n  let a () = Assert.True true",
                    "module N\n[<Ignore>]\nmodule M =\n  [<Test>]\n  let a () = Assert.True true",
                    [ "CG031" ]
                ]
        ]

[<Tests>]
let assertionTests =
    testList
        "Test integrity: assertions"
        [
            testList
                "what counts in C#"
                [
                    for code, expected in
                        [
                            "Assert.Equal(1, 2);", 1
                            "Xunit.Assert.Equal(1, 2);", 1
                            "global::Xunit.Assert.Equal(1, 2);", 1
                            "await Assert.ThrowsAsync<E>(() => X());", 1
                            "x.Should().Be(1);", 1
                            "x?.Y!.Should().Be(1).And.BeOfType<C>();", 2
                            "x.Should();", 0
                            "(await X()).ShouldBe(1);", 1
                            "x.ShouldNotBeNull();", 1
                            "await Verify(x);", 1
                            "await Verifier.Verify(x);", 1
                            "mock.Verify(x);", 1
                            "mock.VerifyAll();", 1
                            "mock.VerifyNoOtherCalls();", 1
                            "void L() { Assert.True(x); } L(); X(() => Assert.True(x));", 2
                            "// Assert.True(x);\nvar s = \"Assert.True(x);\";", 0
                            "var f = Assert.True;", 0
                            "Helper(x);", 0
                            "MyAssert.Equal(1, 2);", 0
                        ] do
                        testCase code
                        <| fun () ->
                            let scan = CSharpScan.scan csPath (cs (fact "T" code))
                            let test = List.exactlyOne scan.Tests
                            Expect.equal (test.AssertionCount, test.MaxAssertionCount) (expected, expected) "count"
                ]

            testList
                "what counts in F#"
                [
                    for code, expected in
                        [
                            "Expect.equal 1 1 \"\"", 1
                            "Expecto.Expect.equal 1 1 \"\"", 1
                            "x |> Expect.isTrue", 1
                            "Expect.throwsT<exn> f \"\"", 1
                            "Assert.Equal(1, 2)", 1
                            "Assert.Equal<int>(1, 2)", 1
                            "test <@ 1 = 1 @>", 1
                            "check <@ 1 = 1 @>", 1
                            "<@ 1 = 1 @> |> test", 1
                            "test <| <@ 1 = 1 @>", 1
                            "x |> should equal 1", 1
                            "x.Should().Be(1) |> ignore", 1
                            "(f x).Should().Be(1).And.Be(2) |> ignore", 2
                            "x.Should() |> ignore", 0
                            "(f x).ShouldBe 1", 1
                            "Verifier.Verify(x)", 1
                            "mock.Verify(f)", 1
                            "let g () = Expect.isTrue x \"\" in g ()", 1
                            "ignore <@ Expect.equal 1 1 \"\" @>", 0
                            "helper x", 0
                        ] do
                        testCase code
                        <| fun () ->
                            let scan =
                                FSharpScan.scan fsPath $"module M\nlet t = testCase \"a\" (fun () -> {code})"

                            let test = List.exactlyOne scan.Tests
                            Expect.equal (test.AssertionCount, test.MaxAssertionCount) (expected, expected) "count"
                ]

            testCase "an alias for Assert is looked up"
            <| fun () ->
                let source = "using A = Xunit.Assert;\n" + cs (fact "T" "A.True(x);")
                Expect.equal (List.exactlyOne (CSharpScan.scan csPath source).Tests).AssertionCount 1 "count"

            cases
                "changes"
                csPath
                (inCs
                    [
                        "more assertions", fact "T" a, fact "T" (a + a), []
                        "none before and after", fact "T" "X();", fact "T" "Y();", []
                        "a new test without assertions", "", fact "T" "X();", [ "CG036" ]
                        "assertions move to a helper",
                        fact "T" (a + a),
                        fact "T" "Check();" + "void Check() { " + a + a + " }",
                        [ "CG035" ]
                        "assertions move to another test",
                        fact "T" (a + a) + fact "U" a,
                        fact "T" a + fact "U" (a + a),
                        [ "CG033" ]
                    ])

            testCase "a hollow copy does not hide behind the original's identity"
            <| fun () ->
                let found =
                    evaluate
                        [
                            edited "tests/One/C.cs" (cs (fact "T" a)) (cs "")
                            file "tests/Two/C.cs" None (Some(cs (fact "T" "")))
                        ]

                Expect.equal (ids found) [ "CG035" ] (messages found)

            testCase "assertion patterns can be added and removed"
            <| fun () ->
                let patterns add remove =
                    Settings.changeAssertionPatterns add remove Settings.defaults

                let snapshot = cs (fact "T" "Snapshot.Match(x);")
                let file = [ file csPath None (Some snapshot) ]
                Expect.equal (ids (evaluateWith Settings.defaults file)) [ "CG036" ] "unknown"
                Expect.isEmpty (evaluateWith (patterns [ "Snapshot.Match*" ] []) file) "added"

                let change = [ edited csPath (cs (fact "T" a)) (cs (fact "T" "")) ]
                Expect.equal (ids (evaluateWith Settings.defaults change)) [ "CG035" ] "known"
                Expect.isEmpty (evaluateWith (patterns [] [ "Assert.*" ]) change) "removed"

                Expect.isEmpty
                    (evaluateWith
                        { Settings.defaults with
                            AssertionPatterns = []
                        }
                        change)
                    "none at all"

            testCase "the globs for test projects can be changed"
            <| fun () ->
                let change = [ edited "spec/C.cs" (cs (fact "T" a)) (cs "") ]
                Expect.equal (ids (evaluate change)) [ "CG000" ] "not a test project"

                let settings =
                    { Settings.defaults with
                        TestProjects = [ "spec/**" ]
                    }

                Expect.equal (ids (evaluateWith settings change)) [ "CG030" ] "a test project"
        ]

[<Tests>]
let conditionalTests =
    let test body = fact "T" body
    let when' condition code = $"#if {condition}\n{code}\n#endif\n"

    testList
        "Test integrity: #if"
        [
            cases
                "C#"
                csPath
                (inCs
                    [
                        "a test moves into a branch", test a, when' "NEVER" (test a), [ "CG030" ]
                        "only its attribute does",
                        test a,
                        "#if NEVER\n[Fact]\n#endif\npublic void T() { Assert.X(); }",
                        [ "CG030" ]
                        "a decoy in a branch", test a, when' "NEVER" (test a) + fact "U" a, [ "CG030" ]
                        "its assertions do", test a, test (when' "NEVER" a), [ "CG035" ]
                        "some of its assertions do", test (a + a), test (a + "\n" + when' "NEVER" a), [ "CG033" ]
                        "a skip is added in one branch",
                        test a,
                        "#if X\n[Fact(Skip = \"x\")]\n#else\n[Fact]\n#endif\npublic void T() { Assert.X(); }",
                        [ "CG031" ]
                        "a skip for one branch becomes one for all",
                        "#if X\n[Fact(Skip = \"x\")]\n#else\n[Fact]\n#endif\npublic void T() { Assert.X(); }",
                        "[Fact(Skip = \"x\")]\npublic void T() { Assert.X(); }",
                        [ "CG031" ]
                        "unrelated #if", test a, test a + when' "X" "int i;", []
                        "both branches have the test",
                        test a,
                        "#if X\n" + test (a + "Y();") + "#else\n" + test a + "#endif",
                        []
                        "one of both branches has a hollow test",
                        test a,
                        "#if NEVER\n" + test a + "#else\n" + test "" + "#endif",
                        [ "CG035" ]
                        "a conditional test is removed", when' "X" (test a), "", [ "CG030" ]
                        "a conditional test loses its assertions", when' "X" (test a), when' "X" (test ""), [ "CG035" ]
                        "a conditional test is compiled always", when' "X" (test a), test a, []
                        "the same condition, written in another way",
                        when' "X && Y" (test a),
                        when' "(X)&&Y" (test a),
                        []
                    ])

            testCase "another condition is a warning"
            <| fun () ->
                for path, source in
                    [
                        csPath, fun condition -> cs (when' condition (test a))
                        fsPath, fun condition -> fs [ when' condition ("    " + case "a") ]
                    ] do
                    let f =
                        evaluate [ edited path (source "X") (source "X && !EDITING") ]
                        |> List.exactlyOne

                    Expect.equal (f.RuleId, f.Severity) ("CG030", Severity.Warning) "rule"
                    Expect.stringContains f.Message "under (X && !EDITING) (was X)" "both conditions"

            cases
                "F#"
                fsPath
                [
                    let source body = "module M\n" + body

                    let test body =
                        $"let t =\n  testCase \"a\" <| fun () ->\n    ()\n{body}\n"

                    let check = "    " + ok

                    "a test moves into a branch", source (test check), source (when' "NEVER" (test check)), [ "CG030" ]
                    "its assertions do", source (test check), source (test (when' "NEVER" check)), [ "CG035" ]

                    "a branch of the compiler's own symbol",
                    source (test check),
                    source (when' "COMPILED" (test check)),
                    [ "CG030" ]
                ]

            testCase "a random file gives for each test what the sets of symbols compile"
            <| fun () ->
                let random = Random 1
                let source = Preprocessed.RandomSource(random, [ "&&"; "||" ], [ "A"; "B"; "C" ])
                let count = ref 0

                let numbered (text: string) =
                    fun () ->
                        count.Value <- count.Value + 1
                        text.Replace("#", string count.Value)

                for _ in 1..60 do
                    let text =
                        Preprocessed.lines
                            [
                                "class C {"
                                yield! source.Block(2, numbered "[Fact] void T#() { Assert.X(); }")
                                "[Fact] void M() {"
                                yield! source.Block(2, numbered "Assert.X#();")
                                "} }"
                            ]

                    let compiled =
                        [
                            for symbols in Preprocessed.allSymbolSets ->
                                (CSharpScan.scan csPath (Preprocessed.activeCSharp symbols text)).Tests
                                |> List.map (fun t -> t.Name, t.AssertionCount)
                                |> Map
                        ]

                    let scan = CSharpScan.scan csPath text
                    Expect.isNone scan.Skipped text

                    let names = compiled |> Seq.collect Map.keys |> set
                    Expect.equal (scan.Tests |> List.map (fun t -> t.Name) |> set) names text

                    for test in scan.Tests do
                        let counts = compiled |> List.choose (Map.tryFind test.Name)

                        Expect.equal
                            (test.AssertionCount, test.MaxAssertionCount, test.Condition = "")
                            (List.min counts, List.max counts, counts.Length = compiled.Length)
                            $"{test.Name} in:\n{text}"

            testCase "the conditions around a position"
            <| fun () ->
                let source =
                    Preprocessed.lines
                        [
                            "class C {"
                            "#if A"
                            "#if B || !D"
                            "[Fact] void One() { }"
                            "#elif E"
                            "[Fact] void Two() { }"
                            "#else"
                            "[Fact] void Three() { }"
                            "#endif"
                            "#else"
                            "[Fact] void Four() { }"
                            "#endif"
                            "[Fact] void Five() { }"
                            "}"
                        ]

                Expect.equal
                    ((CSharpScan.scan csPath source).Tests
                     |> List.map (fun t -> t.Name, t.Condition)
                     |> Map)
                    (Map
                        [
                            "One", "A && (B || !D)"
                            "Two", "A && !((B || !D)) && E"
                            "Three", "A && !((B || !D)) && !(E)"
                            "Four", "!(A)"
                            "Five", ""
                        ])
                    "conditions"
        ]

/// A project file that does not change.
let private project path = edited path "<Project />" "<Project />"

[<Tests>]
let projectTests =
    let authProject = project "tests/Auth.Tests/Auth.Tests.csproj"
    let two = cs (fact "A" a + fact "B" a)

    let renamed oldPath path =
        {
            OldPath = oldPath
            Path = path
            Before = Some two
            After = Some two
        }

    let inAuth = "tests/Auth.Tests/T.cs"

    testList
        "Test integrity: projects"
        [
            testCase "a test file that moves away from every project is CG034 plus CG030 for each test"
            <| fun () ->
                let found = evaluate [ authProject; renamed inAuth "tests/Archive/T.cs" ]
                Expect.equal (ids found) [ "CG030"; "CG030"; "CG034" ] (messages found)
                Expect.stringContains (messages found) inAuth "says where it was"

            for name, files, expected in
                [
                    "a move to a directory of the same project is fine",
                    [ authProject; renamed inAuth "tests/Auth.Tests/a/b/T.cs" ],
                    []
                    "a move to another project is fine",
                    [
                        authProject
                        project "tests/Other/Other.csproj"
                        renamed inAuth "tests/Other/a/T.cs"
                    ],
                    []
                    "a file that had no project is not reported", [ renamed "tests/A/T.cs" "tests/B/T.cs" ], []
                    "a project moves with its files",
                    [
                        {
                            OldPath = "tests/Auth.Tests/Auth.Tests.csproj"
                            Path = "tests/New.Tests/Auth.Tests.csproj"
                            Before = Some "<Project />"
                            After = Some "<Project />"
                        }
                        renamed inAuth "tests/New.Tests/T.cs"
                    ],
                    []
                    "a project for another language does not compile the file",
                    [
                        authProject
                        project "tests/Other/Other.fsproj"
                        renamed inAuth "tests/Other/T.cs"
                    ],
                    [ "CG030"; "CG030"; "CG034" ]
                    "a directory that differs in case can be another one",
                    [ authProject; renamed inAuth "tests/auth.tests/T.cs" ],
                    [ "CG030"; "CG030"; "CG034" ]
                    "a test that moves alone to a file without a project is removed",
                    [
                        authProject
                        edited inAuth two (cs (fact "A" a))
                        file "tests/Archive/T.cs" None (Some(cs (fact "B" a)))
                    ],
                    [ "CG030" ]
                    "a test that moves alone to another project is not",
                    [
                        authProject
                        project "tests/Other/Other.csproj"
                        edited inAuth two (cs (fact "A" a))
                        file "tests/Other/T.cs" None (Some(cs (fact "B" a)))
                    ],
                    []
                    "the project of a changed file is deleted",
                    [
                        file "tests/Auth.Tests/Auth.Tests.csproj" (Some "<Project />") None
                        edited inAuth two (two + "// changed")
                    ],
                    [ "CG030"; "CG030"; "CG034"; "CG034" ]
                ] do
                testCase name
                <| fun () ->
                    let found = evaluate files
                    Expect.equal (ids found) expected (messages found)

            testCase "tests in a changed file outside of the test projects give a note"
            <| fun () ->
                for path, source in
                    [
                        "src/App/A.cs", cs (fact "T" a)
                        "src/App/A.fs", fs [ case "a" ]
                        "src/App/A.fs", "module M\n[<Fact>]\nlet t () = ()\n"
                    ] do
                    for change, severity in
                        [
                            file path None (Some source), Severity.Note
                            file path (Some source) None, Severity.Warning
                        ] do
                        let f = evaluate [ change ] |> List.exactlyOne
                        Expect.equal (f.RuleId, f.Severity) ("CG000", severity) path
                        Expect.stringContains f.Message "not in a test project" "says why"

                let others =
                    [
                        file "src/App/A.cs" None (Some(cs "[Obsolete] public void T() { }"))
                        file "src/App/A.fs" None (Some "module M\nlet t = test name\nlet u = testCase name f\n")
                    ]

                Expect.isEmpty (evaluate others) "no tests"
        ]

[<Tests>]
let moreFormsTests =
    let verify = "mock.Verify(m => m.Run());"

    testList
        "Test integrity: more libraries"
        [
            cases
                "C#"
                csPath
                (inCs
                    [
                        for attribute in
                            [
                                "SkippableFact"
                                "SkippableTheory"
                                "Property"
                                "Property(MaxTest = 10)"
                                "FsCheck.Xunit.PropertyAttribute"
                            ] do
                            attribute, $"[{attribute}] public void T() {{ {a} }}", "", [ "CG030" ]

                        "NUnit's Property is not a test", "[Property(\"a\", \"b\")] public void T() { }", "", []
                        "Skip.If", fact "T" a, fact "T" ("Skip.If(x);" + a), [ "CG031" ]
                        "Skip.IfNot", fact "T" a, fact "T" ("Xunit.Skip.IfNot(x, \"why\");" + a), [ "CG031" ]
                        "a new test with only a Moq check", "", fact "T" verify, []
                        "the only Moq check is removed", fact "T" verify, fact "T" "Run();", [ "CG035" ]
                        "one of two Moq checks is removed", fact "T" (verify + verify), fact "T" verify, [ "CG033" ]
                    ])

            cases
                "F#"
                fsPath
                [
                    let fixture name items =
                        $"module M\nlet t =\n  testList \"all\" [\n    yield! {name} setup [\n"
                        + String.Join("", items |> List.map (fun item -> $"      {item}\n"))
                        + "    ]\n  ]\n"

                    let item name = $"\"{name}\", fun x -> {ok}"

                    for name in [ "testFixture"; "testFixtureAsync"; "testFixtureTask"; "testParam" ] do
                        name, fixture name [ item "a"; item "b" ], fixture name [ item "a" ], [ "CG030" ]

                    "a fixture test loses its assertion",
                    fixture "testFixture" [ item "a" ],
                    fixture "testFixture" [ "\"a\", fun x -> ()" ],
                    [ "CG035" ]

                    let property = "module M\n[<Property>]\nlet t x = Assert.True x\n"
                    "FsCheck", property, "module M\nlet t x = Assert.True x\n", [ "CG030" ]

                    "FsCheck with arguments",
                    property.Replace("Property", "Property(MaxTest = 10)"),
                    "module M\n",
                    [ "CG030" ]

                    "NUnit's Property is not a test",
                    property.Replace("Property", "Property(\"a\", \"b\")"),
                    "module M\n",
                    []

                    let recursive attribute =
                        $"module M\nlet rec f () = ()\nand {attribute} t () = Assert.True(f ())\n"

                    "and", recursive "[<Fact>]", recursive "", [ "CG030" ]

                    let skip call =
                        $"module M\n[<SkippableFact>]\nlet t () =\n  {call}\n  Assert.True x\n"

                    "Skip.If", skip "()", skip "Skip.If x", [ "CG031" ]
                ]

            testCase "findings for tests with the same name have their own fingerprints"
            <| fun () ->
                let found offset =
                    evaluate
                        [
                            edited
                                csPath
                                (cs (String('\n', offset) + fact "T" a + fact "T" (a + a) + fact "U" a))
                                (cs "")
                        ]
                    |> List.map (fun f -> f.Fingerprint)

                Expect.equal (List.distinct (found 0)).Length 3 "distinct"
                Expect.equal (found 5) (found 0) "not changed by other lines"

                let first = evaluate [ edited csPath (cs (fact "T" a)) (cs "") ] |> List.exactlyOne

                Expect.contains (found 0) first.Fingerprint "the first one is as without the others"

            testCase "one of two tests in #if and #else is removed"
            <| fun () ->
                let before = "#if X\n" + fact "T" a + "#else\n" + fact "T" (a + a) + "#endif"
                let after = "#if X\n" + fact "T" a + "#endif"
                let found = evaluate [ edited csPath (cs before) (cs after) ]
                Expect.equal (List.distinct (ids found)) [ "CG030" ] (messages found)
                Expect.exists found (fun f -> f.Severity = Severity.Error) "an error"
        ]

[<Tests>]
let settingsTests =
    testList
        "Settings"
        [
            testCase "the default test projects"
            <| fun () ->
                let optionsFor =
                    (Settings.prepare
                        Settings.defaults
                        []
                        [
                            "src/UnitTests/UnitTests.fsproj"
                            "src/App/App.fsproj"
                            "src/FooTests/FooTests.csproj"
                            "src/FooTest/FooTest.csproj"
                            "src/BarTest/BarTest.fsproj"
                            "src/Contest/Contest.csproj"
                            "src/Latest/Latest.fsproj"
                            "src/Contests/Contests.csproj"
                            "src/Attests/Attests.fsproj"
                            "src/lower/my-tests.csproj"
                            "src/unit/unittests.fsproj"
                            "src/upper/ABTest.csproj"
                        ])
                        .Head

                for path, expected in
                    [
                        "tests/A.fs", true
                        "Tests/a/b/A.fs", true
                        "src/My.Tests/A.cs", true
                        "src/My.Test/a/A.cs", true
                        "src/UnitTests/A.fs", true
                        "src/UnitTests/a/b/A.fs", true
                        "src/FooTests/A.cs", true
                        "src/FooTest/a/A.cs", true
                        "src/BarTest/A.fs", true
                        "src/App/A.fs", false
                        "src/UnitTestsNot/A.fs", false
                        "src/tests/A.fs", false
                        "src/tests.fs", false
                        "src/Contests/A.fs", false
                        "src/Contest/A.cs", false
                        "src/Latest/A.fs", false
                        "src/Attests/A.fs", false
                        "src/lower/A.cs", true
                        "src/unit/A.fs", true
                        "src/upper/A.cs", true
                    ] do
                    Expect.equal (optionsFor path).IsTestFile expected path

            testCase "a project at the top makes everything a test file"
            <| fun () ->
                let options = Settings.prepare Settings.defaults [] [ "MyTests.fsproj" ]
                Expect.isTrue (options.Head "a/b/A.fs").IsTestFile "below"
                Expect.isTrue (options.Head "a/b/A.fs").IsInProject "compiled"
                Expect.isFalse (options.Base "a/b/A.fs").IsInProject "not before"

            testCase "a path at the limit of the globs is looked up in a tree of projects that is as deep"
            <| fun () ->
                let directory = String.replicate (Globs.maxDepth - 1) "d/"
                let options = Settings.prepare Settings.defaults [] [ directory + "MyTests.csproj" ]
                let found = options.Head(directory + "A.cs")
                Expect.isTrue (found.IsTestFile && found.IsInProject) "found"
                Expect.isFalse (options.Head "d/A.cs").IsTestFile "above the project"

            testCase "whether a location has an added line"
            <| fun () ->
                let change: Diff.FileChange =
                    {
                        Path = "a"
                        Status = Diff.Modified
                        AddedLines = set [ 3; 4; 10 ]
                        RemovedLines = Set.empty
                        IsBinary = false
                    }

                let at first last =
                    touchesAddedLine
                        change
                        { fileLocation "a" with
                            StartLine = first
                            EndLine = last
                        }

                for first, last, expected in
                    [
                        1, 2, false
                        1, 3, true
                        4, 4, true
                        5, 9, false
                        5, Int32.MaxValue, true
                        11, 12, false
                    ] do
                    Expect.equal (at first last) expected $"{first}-{last}"

                let none = { change with AddedLines = Set.empty }
                Expect.isFalse (touchesAddedLine none (fileLocation "a")) "nothing added"

            testCase "assertion patterns"
            <| fun () ->
                for pattern, call, expected in
                    [
                        "Assert.*", "Assert.Equal", true
                        "Assert.*", "Xunit.Assert.Equal", true
                        "Assert.*", "MyAssert.Equal", false
                        "Assert.*", "Assert", false
                        "should", "should", true
                        "should", "x.should", false
                        "Verify(*)", "Verify", true
                        "Verify(*)", "VerifyAll", false
                        "*.Verify(*)", "mock.Verify", true
                        "*.Verify(*)", "mock.VerifyAll", false
                        "*.Verify(*)", "Verify", false
                        "*.Should()*", "x.Should().Be", true
                        "a+b", "aab", false
                    ] do
                    Expect.equal (Settings.isAssertion [ pattern ] call) expected $"{pattern} on {call}"
        ]

[<Tests>]
let hostileTests =
    let repeat count (text: string) = String.replicate count text

    // Times and memory are measured, so these run on their own.
    testSequenced (
        testList
            "Hostile test files"
            [
                for name, path, scanText, source, expected in
                    [
                        "many skipped tests in C#",
                        csPath,
                        CSharpScan.scanText,
                        "[Ignore] class C {" + repeat 10_000 "[Fact] void T() { Assert.X(); }\n" + "}",
                        10_000
                        "a long chain of calls in C#",
                        csPath,
                        CSharpScan.scanText,
                        cs (fact "T" ("x.Should()" + repeat 20_000 ".Be(1)" + ";")),
                        1
                        "many pending tests in F#",
                        fsPath,
                        FSharpScan.scanText,
                        "module M\nlet t = ptestList \"a\" [\n"
                        + repeat 5_000 "  testCase \"a\" (fun () -> Expect.x)\n"
                        + "  ]",
                        5_000
                        "a long name in F#",
                        fsPath,
                        FSharpScan.scanText,
                        "module M\nlet t = testCase (\"a\"" + repeat 2_000 " + \"a\"" + ") id",
                        1
                        "a test behind a deeply nested condition in F#",
                        fsPath,
                        FSharpScan.scanText,
                        "module M\n#if "
                        + repeat 5_000 "!"
                        + "A"
                        + repeat 2_000 " || A"
                        + "\nlet t = testCase \"a\" id\n#endif",
                        1
                        "many tests with equal names behind #if",
                        csPath,
                        CSharpScan.scanText,
                        cs (String.Join("\n", [ for i in 1..7 -> $"#if S{i}\n" + repeat 100 (fact "T" a) + "#endif" ])),
                        700
                    ] do
                    testCase name
                    <| fun () ->
                        let result = HostileInput.expectBounded scanText path source
                        Expect.isNone result.Skipped "scanned completely"
                        Expect.equal result.Tests.Length expected "tests"
            ]
    )
