/// CG050, CG051, CG060 and CG061.
module AgentGates.ChangeGuard.Tests.ShapeRuleTests

open System
open System.IO
open Expecto
open AgentGates.Core.Findings
open AgentGates.ChangeGuard
open AgentGates.ChangeGuard.Tests.RuleMatrix
open AgentGates.TestSupport.FixtureRepo

let private csFile (body: string list) =
    String.Join("\n", [ "class C"; "{" ] @ body @ [ "}"; "" ])

let private fsFile (body: string list) =
    String.Join("\n", [ "module M"; "" ] @ body @ [ "let z = 1"; "" ])

[<Tests>]
let csharpMatrixTests =
    matrix
        {
            Name = "Comments in C#"
            Extension = ".cs"
            File = csFile
            BodyLine = 3
            Unrelated = "    int unrelated;"
        }
        [
            "CG060", Severity.Note, "    // TODO: later", "//"
            "CG061", Severity.Warning, "    // var a = Load();\n    // Save(a);\n    // Close(a);", "//"
        ]

[<Tests>]
let fsharpMatrixTests =
    matrix
        {
            Name = "Comments in F#"
            Extension = ".fs"
            File = fsFile
            BodyLine = 3
            Unrelated = "let unrelated = 1"
        }
        [
            "CG060", Severity.Note, "let a = 1 // FIXME later", "//"
            "CG061", Severity.Warning, "// let a = load ()\n// a |> save\n// let b = close a", "//"
        ]

let private ids rule (findings: Finding list) =
    findings |> List.filter (fun f -> f.RuleId = rule) |> List.map startLine

[<Tests>]
let commentTests =
    let added path file (body: string) =
        change path (file []) (file [ body.Trim '\n' ])

    let cases rule path file (list: (string * string * int list) list) =
        testList
            $"{rule} {path}"
            [
                for name, body, expected in list do
                    testCase name
                    <| fun () -> Expect.equal (ids rule (added path file body)) expected "lines"
            ]

    testList
        "Comments"
        [
            testCase "3 added lines of commented-out C# are CG061, and a 3-line prose comment is not"
            <| fun () ->
                let code = "// if (user == null)\n// {\n//     return false;\n// }"

                let prose =
                    "// Returns the first match. We let the caller decide\n// what to do with the others, because some callers\n// return early and others read the whole list."

                Expect.equal (ids "CG061" (added "a.cs" csFile code)) [ 3 ] "code"
                Expect.equal (ids "CG061" (added "a.cs" csFile prose)) [] "prose"

            cases
                "CG061"
                "a.cs"
                csFile
                [
                    "two lines", "// a();\n// b();", []
                    "a block comment", "/*\n a();\n b();\n c();\n*/", [ 4 ]
                    "a block comment with stars", "/*\n * a();\n * b();\n * c();\n */", [ 4 ]
                    "empty lines between", "// a();\n//\n// b();\n//\n// c();", [ 3 ]
                    "documentation", "/// a();\n/// b();\n/// c();", []
                    "documentation before two lines", "/// a();\n// b();\n// c();", []
                    "behind code", "int a; // a();\nint b; // b();\nint c; // c();", []
                    "separate comments", "// a();\nint a;\n// b();\nint b;\n// c();", []
                    "in a string", "string s = @\"\n// a();\n// b();\n// c();\n\";", []
                    "less than 60 %", "// a();\n// b\n// c\n// d();\n// e", []
                ]

            cases
                "CG061"
                "a.fs"
                fsFile
                [
                    "a block comment", "(*\nlet a = 1\nlet b = 2\na |> f\n*)", [ 4 ]
                    "documentation", "/// let a = 1\n/// let b = 2\n/// let c = 3", []
                ]

            cases
                "CG060"
                "a.cs"
                csFile
                [
                    "every marker", "// TODO a\n// FIXME b\n// HACK c\n// XXX d", [ 3; 4; 5; 6 ]
                    "in a block comment", "/* a\n   TODO b */", [ 4 ]
                    "in documentation", "/// TODO a", [ 3 ]
                    "other words", "// TodoItem, mastodon, XXXL, todo", []
                    "in code", "int TODO = 1; string s = \"TODO\";", []
                    "in both branches of #if", "#if A\n// TODO a\n#else\n// TODO b\n#endif", [ 4; 6 ]
                ]

            testCase "lines that were there before do not count"
            <| fun () ->
                let before = csFile [ "    // a();"; "    // b();" ]
                let after = csFile [ "    // a();"; "    // b();"; "    // c();" ]
                Expect.isEmpty (change "a.cs" before after) "only one line is new"

            testCase "many comments on one line take linear time"
            <| fun () ->
                let source = "class C { }" + String(' ', 900_000) + String.replicate 200_000 "/**/ "
                let watch = Diagnostics.Stopwatch.StartNew()
                let scan = CSharpScan.scan "a.cs" source
                Expect.isNone scan.Skipped "scanned"
                Expect.hasLength scan.Comments 200_000 "comments"
                Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 20.0) "time"
        ]

let private runCli (repo: FixtureRepo) (args: string list) =
    use out = new StringWriter()
    use err = new StringWriter()
    let code = Cli.run out err (Array.ofList ([ "--repo"; repo.Root ] @ args))
    code, out.ToString(), err.ToString()

[<Tests>]
let sizeTests =
    testList
        "CG050 and CG051"
        [
            testCase "files outside of --scope are one CG050 with at most 20 paths"
            <| fun () ->
                use repo = FixtureRepo.Create()
                repo.Commit "base" |> ignore
                repo.Write("src/Auth/A.cs", "class A { }\n")
                repo.Write("docs/a.md", "x\n")

                for i in 10..31 do
                    repo.Write($"src/Other/F{i}.cs", $"class F{i} {{ }}\n")

                let _, out, _ = runCli repo []
                Expect.isFalse (out.Contains "CG050") "only with --scope"
                let code, out, _ = runCli repo [ "--scope"; "src/Auth/**"; "--scope"; "docs/**" ]
                Expect.equal code 0 "a warning"

                Expect.stringContains
                    out
                    "W CG050  diff spread: 22 of 24 changed files are outside scope src/Auth/**, docs/**: src/Other/F10.cs, "
                    "counts"

                Expect.stringContains out "src/Other/F29.cs and 2 more" "20 paths"
                let _, out, _ = runCli repo [ "--scope"; "**/*" ]
                Expect.isFalse (out.Contains "CG050") "everything is inside"
                let code, _, err = runCli repo [ "--scope"; " " ]
                Expect.equal code 2 "a blank glob is a mistake"
                Expect.stringContains err "--scope" "says so"

            testCase "a file that moves into the scope was outside"
            <| fun () ->
                use repo = FixtureRepo.Create()
                repo.Write("src/Other/A.cs", "class A { int a; int b; }\n")
                repo.Commit "base" |> ignore
                Directory.CreateDirectory(repo.FullPath "src/Auth") |> ignore
                repo.Git [ "mv"; "src/Other/A.cs"; "src/Auth/A.cs" ] |> ignore
                let _, out, _ = runCli repo [ "--scope"; "src/Auth/**" ]
                Expect.stringContains out "1 of 1 changed files" "reported"

            testCase "more than 25 files or 800 changed lines are CG051"
            <| fun () ->
                use repo = FixtureRepo.Create()
                repo.Write("old.txt", String.replicate 400 "x\n")
                repo.Commit "base" |> ignore

                for i in 1..24 do
                    repo.Write($"f{i}.txt", "")

                let lines (count: int) = String.replicate count "y\n"

                let found () =
                    analyze repo None |> List.map (fun f -> f.RuleId, f.Message)

                // 400 removed and 400 added lines in 25 files.
                repo.Write("old.txt", lines 400)
                Expect.equal (found ()) [] "at the limits"
                repo.Write("f1.txt", "one, without an end of line")

                Expect.equal
                    (found ())
                    [ "CG051", "large change: 801 changed lines (limit 800)" ]
                    "untracked lines count"

                repo.Write("f1.txt", "")
                repo.Write("f25.txt", "")
                Expect.equal (found ()) [ "CG051", "large change: 26 files (limit 25)" ] "files"
        ]
