/// Reading TRX files, and what they mean.
module AgentGates.Gate.Tests.TestResultsTests

open System
open Expecto
open AgentGates.Core.Findings
open AgentGates.Gate

let private trx (results: string) =
    $"<?xml version=\"1.0\" encoding=\"utf-8\"?><TestRun xmlns=\"http://microsoft.com/schemas/VisualStudio/TeamTest/2010\"><Results>{results}</Results></TestRun>"

let private result name outcome (inner: string) =
    $"<UnitTestResult testName=\"{name}\" outcome=\"{outcome}\">{inner}</UnitTestResult>"

let private error message trace =
    $"<Output><StdOut>noise</StdOut><ErrorInfo><Message>{message}</Message><StackTrace>{trace}</StackTrace></ErrorInfo></Output>"

let private parsed text =
    Expect.wantOk (TestResults.parse text) "the results"

let private names (run: TestResults.TestRun) = run.Failures |> List.map _.Name

[<Tests>]
let tests =
    testList
        "Test results"
        [
            testCase "a failure has its name, message and places"
            <| fun () ->
                let trace =
                    "   at System.X.Y() in /_/src/X.cs:line 9&#xD;\n   at T.A(Int32 x) in C:\\my repo\\T.cs:line 8&#xD;\n   at T.B()"

                let run =
                    parsed (
                        trx (
                            result "T.A" "Failed" (error "Values differ&#xD;\nExpected: 3&#xD;\nActual:   1" trace)
                            + result "T.B" "Passed" ""
                        )
                    )

                Expect.equal run.Executed 2 "both ran"

                Expect.equal
                    run.Failures
                    [
                        {
                            Name = "T.A"
                            Message = "Values differ Expected: 3 Actual:   1"
                            Frames = [ "/_/src/X.cs", 9; "C:\\my repo\\T.cs", 8 ]
                        }
                    ]
                    "the failure"

            testCase "a stack trace in the message, as Expecto has it"
            <| fun () ->
                let message =
                    "\nshould be five.\nexpected: 5\n  actual: 2\n   at T.tests@4.Invoke(Unit unitVar0) in /r/T.fs:line 4\n"

                let run = parsed (trx (result "L.bad" "Failed" (error message "")))
                Expect.equal run.Failures[0].Message "should be five. expected: 5 actual: 2" "message"
                Expect.equal run.Failures[0].Frames [ "/r/T.fs", 4 ] "place"

            testCase "every outcome that is not known to be harmless is a failure"
            <| fun () ->
                for outcome in [ "Failed"; "Error"; "Timeout"; "Aborted"; "Disconnected"; "something" ] do
                    Expect.equal (names (parsed (trx (result "a" outcome "")))) [ "a" ] outcome

                Expect.equal (names (parsed (trx "<UnitTestResult testName=\"a\" />"))) [ "a" ] "without one"

                for outcome in [ "Passed"; "Inconclusive"; "Warning" ] do
                    Expect.equal (parsed (trx (result "a" outcome ""))) { Executed = 1; Failures = [] } outcome

                Expect.equal
                    (parsed (trx (result "a" "NotExecuted" "")))
                    { Executed = 0; Failures = [] }
                    "a skipped test did not run"

            testCase "rows of data are results of their own"
            <| fun () ->
                let row name outcome =
                    result name outcome (if outcome = "Failed" then error "no" "" else "")

                let outer inner =
                    trx (result "T" "Failed" $"<InnerResults>{inner}</InnerResults>")

                Expect.equal
                    (names (parsed (outer (row "T (1)" "Passed" + row "T (2)" "Failed"))))
                    [ "T (2)" ]
                    "the row"

                Expect.equal (names (parsed (outer (row "T (1)" "Passed")))) [ "T" ] "only the outer one failed"

                let both =
                    result "S" "Failed" ""
                    + result "T" "Failed" $"""<InnerResults>{row "T (1)" "Passed"}</InnerResults>"""

                Expect.equal (names (parsed (trx both))) [ "S"; "T" ] "also after another failure"

            testCase "what is no result is an error"
            <| fun () ->
                for text in
                    [
                        ""
                        "x"
                        "<a>"
                        "<a />"
                        trx "" + "x"
                        "<!DOCTYPE a [<!ENTITY b \"c\">]><TestRun>&b;</TestRun>"
                    ] do
                    Expect.isError (TestResults.parse text) text

            testCase "very deep elements are refused in time"
            <| fun () ->
                let deep = String.replicate 100_000 "<a>" + String.replicate 100_000 "</a>"
                let watch = Diagnostics.Stopwatch.StartNew()
                let text = trx (result "a" "Failed" (error deep deep))
                Expect.stringContains (Expect.wantError (TestResults.parse text) "refused") "in each other" "why"
                Expect.isLessThan watch.Elapsed (TimeSpan.FromSeconds 10.0) "time"

            testCase "the place is the first one in the repository, and equal failures count once"
            <| fun () ->
                let failure: TestResults.Failure =
                    {
                        Name = "T.A"
                        Message = ""
                        Frames = [ "/other/X.cs", 9; "/r/T.cs", 8; "/r/U.cs", 7 ]
                    }

                let place (path: string) =
                    if path.StartsWith "/r/" then
                        Some(path.Substring 3)
                    else
                        None

                let found =
                    TestStep.toFindings
                        place
                        [
                            failure
                            failure
                            { failure with
                                Name = "T.B"
                                Frames = []
                            }
                        ]

                Expect.equal
                    (found
                     |> List.map (fun f -> f.RuleId, f.Message, f.Location |> Option.map (fun l -> l.Path, l.StartLine)))
                    [ "GATE020", "T.A: failed", Some("T.cs", 8); "GATE020", "T.B: failed", None ]
                    "findings"

                Expect.all found (fun f -> f.Severity = Severity.Error) "errors"

            testCase "the test platform of global.json"
            <| fun () ->
                let uses = TestStep.usesTestingPlatform
                Expect.isTrue (uses "{ \"test\": { \"runner\": \"Microsoft.Testing.Platform\" }, /* x */ }") "chosen"

                for text in
                    [
                        "{}"
                        "{ \"test\": { \"runner\": \"VSTest\" } }"
                        "{ \"test\": 1 }"
                        "[]"
                        "x"
                        ""
                    ] do
                    Expect.isFalse (uses text) text
        ]
