/// For every F# rule: added, pre-existing, moved, duplicated and removed constructs in a real
/// git repository.
module AgentGates.ChangeGuard.Tests.FSharpRuleTests

open System
open Expecto
open AgentGates.Core.Findings
open AgentGates.ChangeGuard.Tests.RuleMatrix
open AgentGates.TestSupport.FixtureRepo

/// Rule, default severity, the line with the construct, and the text the finding points at.
let private cases =
    [
        "CG001", Severity.Error, "#nowarn \"25\"", "#nowarn"
        "CG002", Severity.Error, "[<SuppressMessage(\"Style\", \"IDE0001\")>] let s = 1", "SuppressMessage"
        "CG020", Severity.Error, "let d = Unchecked.defaultof<string>", "Unchecked"
        "CG021", Severity.Warning, "let c (x: exn) = x :?> ArgumentException", ":?>"
        "CG022", Severity.Warning, "let mutable m = 1", "let"
        "CG023", Severity.Note, "let f () = failwith \"x\"", "failwith"
        "CG024", Severity.Warning, "let o (x: obj) = 1", "obj"
        "CG025", Severity.Error, "let w x = match x with | 1 -> () | _ -> ()", "_ ->"
    ]

let private file (body: string list) =
    String.Join("\n", [ "module Demo"; ""; "let before () = 1"; "" ] @ body @ [ "" ])

/// Line of the first body line in `file`.
let private bodyLine = 5

[<Tests>]
let scenarioTests =
    matrix
        {
            Name = "F# rules"
            Extension = ".fs"
            File = file
            BodyLine = bodyLine
            Unrelated = "let unrelated = 1"
        }
        cases

let private change = RuleMatrix.change "src/A.fs"

let private summary (findings: Finding list) =
    findings |> List.map (fun f -> f.RuleId, startLine f)

/// A match with the given last clauses.
let private matching (clauses: string list) =
    file ([ "let w x ="; "    match x with"; "    | Some 1 -> 1" ] @ clauses)

[<Tests>]
let wildcardTests =
    testList
        "CG025 against the base"
        [
            for (name, before, after, expected) in
                [
                    "a wildcard replaces a case", [ "    | None -> 2" ], [ "    | _ -> failwith \"no\"" ], 1
                    "a wildcard is added", [], [ "    | _ -> Unchecked.defaultof<int>" ], 1
                    "the body of a wildcard is hollowed out", [ "    | _ -> 2" ], [ "    | _ -> failwith \"no\"" ], 0
                    "a wildcard returns a real value", [ "    | None -> 2" ], [ "    | _ -> 2" ], 0
                    "the body of a bad wildcard changes",
                    [ "    | _ -> failwith \"a\"" ],
                    [ "    | _ -> failwith \"b\"" ],
                    0
                ] do
                testCase name
                <| fun () ->
                    let found =
                        change (matching before) (matching after)
                        |> List.filter (fun f -> f.RuleId = "CG025")

                    Expect.hasLength found expected "findings"

            testCase "a guarded wildcard in the base does not count as a wildcard"
            <| fun () ->
                let guarded = "    | _ when x = None -> 2"

                let found =
                    change (matching [ guarded ]) (matching [ guarded; "    | _ -> failwith \"no\"" ])

                Expect.contains (summary found) ("CG025", bodyLine + 4) "the new case"
        ]

[<Tests>]
let parseErrorTests =
    testList
        "F# parse errors"
        [
            testCase "a file that does not parse gives a single note"
            <| fun () ->
                let f =
                    change (file []) (file [ "let x = (unbox 1"; "let = failwith" ])
                    |> List.exactlyOne

                Expect.equal (f.RuleId, f.Severity) ("CG000", Severity.Note) "a note"
                Expect.stringContains f.Message "could not parse, skipped" "says why"

            testCase "a file that did not parse before gives a single note"
            <| fun () ->
                let f = change (file [ "let = (" ]) (file []) |> List.exactlyOne
                Expect.equal (f.RuleId, f.Severity) ("CG000", Severity.Note) "a note"

            testCase "a broken #if branch is an error, because the compiler may never see it"
            <| fun () ->
                // With RELEASE defined and FOO not, this compiles and contains a downcast.
                let body =
                    [ "#if RELEASE"; "let x = unbox 1"; "#endif"; "#if FOO"; "let = ("; "#endif" ]

                let f = change (file []) (file body) |> List.exactlyOne
                Expect.equal (f.RuleId, f.Severity) ("CG000", Severity.Error) "an error"

            testCase "findings in the parsed branch are kept when another is broken"
            <| fun () ->
                let body = [ "let x = unbox 1"; "#if FOO"; "let = ("; "#endif" ]
                let rules = change (file []) (file body) |> List.map (fun f -> f.RuleId) |> set
                Expect.equal rules (set [ "CG000"; "CG021" ]) "both"
        ]

[<Tests>]
let fileTests =
    testList
        "F# files"
        [
            for extension in [ "fsi"; "fsx"; "FS" ] do
                testCase $".{extension} files are scanned"
                <| fun () ->
                    let found =
                        RuleMatrix.change $"src/A.{extension}" "module Demo\n" "module Demo\n\n#nowarn \"40\"\n"

                    Expect.equal (summary found) [ "CG001", 3 ] "the directive"

            testCase "a comment that silences an analyzer: new, moved and widened"
            <| fun () ->
                let ignoring what =
                    $"module Demo\n\nlet a = 1 // fsharpanalyzer: {what}\nlet b = 2\n"

                let change (before: string) (after: string) =
                    RuleMatrix.change "src/A.fs" before after |> summary

                let line = ignoring "ignore-line FCC001"
                Expect.equal (change "module Demo\n" line) [ "CG001", 3 ] "new"
                Expect.equal (change line ("module Demo\n\nlet c = 3\n" + line.Substring 13)) [] "moved"
                Expect.equal (change line (ignoring "ignore-file FCC001")) [ "CG001", 3 ] "for the whole file"
                Expect.equal (change line (ignoring "ignore-line FCC001, FCC002")) [ "CG001", 3 ] "one more code"
                Expect.equal (change line "module Demo\n\nlet a = 1\nlet b = 2\n") [] "removed"

                let start =
                    "module Demo\n\n// fsharpanalyzer: ignore-region-start FCC001\nlet a = 1\n"

                Expect.equal
                    (change start (start + "// fsharpanalyzer: ignore-region-end\n"))
                    [ "CG001", 3 ]
                    "the end makes the region"

                let text returns =
                    $"module Demo\n\nlet s = \"{returns}\"\nlet a = \"fsharpanalyzer: ignore-file FCC001,\"\n// why\n"

                Expect.contains (change (text "") (text "\r")) ("CG001", 5) "a lone \\r above it activates it"

                Expect.equal
                    (RuleMatrix.change
                        "src/A.fsi"
                        "module Demo\n"
                        "module Demo\n\n// fsharpanalyzer: ignore-file FCC001\n"
                     |> summary)
                    [ "CG001", 3 ]
                    "in a signature file"

            testCase "an old suppression is not new because the old file could not be read"
            <| fun () ->
                for suppression in [ "#nowarn \"40\""; "// fsharpanalyzer: ignore-file FCC001" ] do
                    let text last =
                        $"module Demo\n\n{suppression}\nlet a = 1\n{last}\n"

                    let found =
                        RuleMatrix.change "src/A.fs" (text "let b = (((") (text "let b = 2")
                        |> List.filter (fun f -> f.RuleId = "CG001")

                    Expect.isEmpty found suppression

            testCase "moving an exception out of a test project is reported"
            <| fun () ->
                use repo = FixtureRepo.Create()
                let throws = file [ "let f () = failwith \"x\"" ]
                repo.Write("tests/A.fs", throws)
                repo.Commit "base" |> ignore
                repo.Delete "tests/A.fs"
                // Different enough that git does not see a rename.
                let others = [ for i in 1..20 -> $"let other{i} = {i}" ]
                repo.Write("src/B.fs", file ("let f () = failwith \"x\"" :: others))
                // Deleting a file of a test project is reported on its own.
                Expect.equal (analyze repo None |> summary) [ "CG034", 0; "CG023", bodyLine ] "new in production code"
        ]
