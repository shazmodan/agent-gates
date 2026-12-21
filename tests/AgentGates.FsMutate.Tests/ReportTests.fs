module AgentGates.FsMutate.Tests.ReportTests

open System
open System.IO
open System.Text.Json.Nodes
open Expecto
open Json.Schema
open AgentGates.Core
open AgentGates.FsMutate
open AgentGates.FsMutate.Model

let private schema (name: string) =
    lazy (JsonSchema.FromText(File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", name))))

let private reportSchema = schema "mutation-testing-report-schema.json"
let private sarifSchema = schema "sarif-schema-2.1.0.json"

let private mutant id line status : Mutant =
    {
        Id = id
        File = "src/A.fs"
        Span =
            {
                Line = line
                Column = 8
                EndLine = line
                EndColumn = 13
            }
        Mutator = "compare"
        Symbol = "A.f"
        Original = "a  < b"
        Replacement = "a <= b"
        Status = status
    }

let private all =
    [
        mutant 0 1 Killed
        mutant 1 2 NoCoverage
        mutant 2 3 Survived
        mutant 3 4 Timeout
        mutant 4 5 CompileError
        { mutant 5 6 (Ignored "multi-line") with
            Replacement = ""
        }
    ]

let private info threshold mutants : Report.Info =
    {
        Version = "1.2.3"
        Threshold = threshold
        Sources = [ "src/A.fs", "module A\n\u001b[31m\"ä\n"; "src/B.fs", "module B\n" ]
        Mutants = mutants
    }

let private isValid (schema: Lazy<JsonSchema>) (json: string) =
    let options = EvaluationOptions(OutputFormat = OutputFormat.List)
    use document = System.Text.Json.JsonDocument.Parse json
    Expect.isTrue (schema.Value.Evaluate(document.RootElement, options).IsValid) json

[<Tests>]
let tests =
    testList
        "Report"
        [
            testCase "the score"
            <| fun () ->
                let score mutants =
                    mutants |> Score.count |> Score.ofCounts

                Expect.equal (score all) (Some 50.0) "two of four; what does not compile or is ignored does not count"
                Expect.equal (score [ mutant 0 1 Killed ]) (Some 100.0) "all"
                Expect.equal (score [ mutant 0 1 Survived; mutant 1 1 NoCoverage ]) (Some 0.0) "none"
                Expect.equal (score []) None "nothing"
                Expect.equal (score [ mutant 0 1 CompileError; mutant 1 1 Pending ]) None "nothing that ran"

            testCase "a score that is too low"
            <| fun () ->
                Expect.isTrue (Score.isBelow 50.1 (Some 50.0)) "below"
                Expect.isFalse (Score.isBelow 50.0 (Some 50.0)) "the same"
                Expect.isFalse (Score.isBelow 100.0 None) "no mutants are never a failure"
                Expect.equal (Score.show 69.99) "69.9 %" "never looks like 70"
                Expect.equal (Score.show 100.0) "100 %" "all"
                Expect.equal (Score.show (100.0 * 14.0 / 19.0)) "73.6 %" "one decimal"

                Expect.equal
                    (Score.ofCounts
                        { Score.count [] with
                            Killed = 29
                            Survived = 71
                        }
                     |> Option.map Score.show)
                    (Some "29 %")
                    "exact"

            testCase "the text has the survivors first, and what is known of each"
            <| fun () ->
                Expect.equal
                    (Report.text (info (Some 80.0) all))
                    ("src/A.fs:3:9 survived (compare): No test fails when `a < b` becomes `a <= b`.\n"
                     + "src/A.fs:2:9 no coverage (compare): No test reaches `a < b`, so none would fail when it becomes `a <= b`.\n"
                     + "\n"
                     + "mutation score 50 % (1 killed, 1 timeout, 1 survived, 1 no coverage, 1 do not compile, 1 ignored)\n"
                     + "The mutation score is 50 %, and has to be at least 80 %.\n")
                    "all of it"

                Expect.equal
                    (Report.text (info (Some 80.0) []))
                    "mutation score n/a: no mutants to test\n"
                    "nothing to say"

                let hostile =
                    { mutant 0 1 Survived with
                        Original = "\"\u001b[31m\""
                    }

                Expect.isFalse ((Report.text (info None [ hostile ])).Contains '\u001b') "no codes for the terminal"

            testCase "only a score below the threshold is a failure"
            <| fun () ->
                Expect.isFalse (Report.isFailure (info None all)) "no threshold"
                Expect.isFalse (Report.isFailure (info (Some 50.0) all)) "enough"
                Expect.isTrue (Report.isFailure (info (Some 51.0) all)) "not enough"
                Expect.isFalse (Report.isFailure (info (Some 100.0) [])) "no mutants"

            testCase "JSON is as the schema of the viewers says"
            <| fun () ->
                for threshold in [ None; Some 0.0; Some 70.5; Some 100.0 ] do
                    for mutants in [ []; all; [ mutant 0 1 Pending ] ] do
                        isValid reportSchema (Report.json (info threshold mutants))

                let report = JsonNode.Parse(Report.json (info None all))
                let files = report["files"].AsObject()
                Expect.equal [ for file in files -> file.Key ] [ "src/A.fs" ] "only files with mutants"
                let mutants = files["src/A.fs"].["mutants"].AsArray()

                Expect.equal
                    [
                        for m in mutants -> m["id"].GetValue<string>(), m["status"].GetValue<string>()
                    ]
                    [
                        "0", "Killed"
                        "1", "NoCoverage"
                        "2", "Survived"
                        "3", "Timeout"
                        "4", "CompileError"
                        "5", "Ignored"
                    ]
                    "statuses"

                Expect.equal
                    (mutants[0].["location"].ToJsonString())
                    "{\"start\":{\"line\":1,\"column\":9},\"end\":{\"line\":1,\"column\":14}}"
                    "columns from 1"

            testCase "SARIF is valid, and has those that no test notices"
            <| fun () ->
                for threshold in [ None; Some 80.0 ] do
                    for mutants in [ []; all ] do
                        isValid sarifSchema (Report.sarif (info threshold mutants))

                let read threshold mutants =
                    let runs =
                        Expect.wantOk (Sarif.read (Report.sarif (info threshold mutants))) "SARIF"

                    runs.Head.Findings

                Expect.equal
                    (read (Some 80.0) all
                     |> List.map (fun f -> f.RuleId, f.Severity, f.Location |> Option.map _.StartLine))
                    [
                        "FSM003", Findings.Severity.Error, None
                        "FSM002", Findings.Severity.Warning, Some 2
                        "FSM001", Findings.Severity.Warning, Some 3
                    ]
                    "rules"

                Expect.equal (read None [ mutant 0 1 Killed ]) [] "nothing"

            testCase "a fingerprint has the place in the code, and no line"
            <| fun () ->
                let fingerprint change =
                    let runs =
                        Expect.wantOk (Sarif.read (Report.sarif (info None [ change (mutant 0 1 Survived) ]))) "SARIF"

                    runs.Head.Findings.Head.Fingerprint

                let first = fingerprint id

                Expect.equal
                    (fingerprint (fun m ->
                        { m with
                            Id = 7
                            Span = { m.Span with Line = 9; EndLine = 9 }
                        }))
                    first
                    "moved"

                Expect.equal (fingerprint (fun m -> { m with Original = "a <   b" })) first "spaces"

                for change in
                    [
                        fun m -> { m with Symbol = "A.g" }
                        fun m -> { m with Mutator = "guard" }
                        fun m -> { m with Original = "a < c" }
                        fun m -> { m with File = "src/B.fs" }
                    ] do
                    Expect.notEqual (fingerprint change) first "another one"
        ]
