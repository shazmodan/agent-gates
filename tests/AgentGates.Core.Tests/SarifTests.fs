module AgentGates.Core.Tests.SarifTests

open System
open System.IO
open System.Text.Json.Nodes
open Expecto
open Json.Schema
open AgentGates.Core
open AgentGates.Core.Findings

let private schema =
    lazy
        (JsonSchema.FromText(
            File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "schemas", "sarif-schema-2.1.0.json"))
        ))

let private finding id severity location props =
    {
        Tool = "change-guard"
        RuleId = id
        Severity = severity
        Message = $"message for {id} <with> \"quotes\" & \u001b[31m"
        Location = location
        Fingerprint = Findings.fingerprint "change-guard" id "src/a.cs" "N.C" id
        Properties = props
    }

let private sampleRun: Sarif.Run =
    {
        ToolName = "change-guard"
        ToolVersion = "0.1.0"
        InformationUri = Some "https://github.com/shazmodan/agent-gates"
        Rules =
            [
                {
                    Id = "CG001"
                    ShortDescription = "New warning suppression"
                    HelpUri = Some "https://github.com/shazmodan/agent-gates/blob/main/docs/rules/CG001.md"
                    HelpText = Some "Remove the suppression and fix the warning."
                    DefaultLevel = Severity.Error
                }
                {
                    Id = "CG010"
                    ShortDescription = "Null-forgiving operator"
                    HelpUri = None
                    HelpText = None
                    DefaultLevel = Severity.Warning
                }
            ]
        Findings =
            [
                finding
                    "CG001"
                    Severity.Error
                    (Some
                        {
                            Path = "src/a b/é.cs"
                            StartLine = 42
                            StartColumn = 1
                            EndLine = 42
                            EndColumn = 30
                        })
                    (Map.ofList [ "metric.value", "23" ])
                finding "CG010" Severity.Warning (Some(fileLocation "src/b.cs")) Map.empty
                finding "CG060" Severity.Note None Map.empty
            ]
    }

[<Tests>]
let tests =
    testList
        "Sarif"
        [
            testCase "written SARIF validates against the SARIF 2.1.0 JSON schema"
            <| fun () ->
                let json = Sarif.write [ sampleRun ]

                let result =
                    schema.Value.Evaluate(
                        System.Text.Json.JsonDocument.Parse(json).RootElement,
                        EvaluationOptions(OutputFormat = OutputFormat.List)
                    )

                let errors =
                    if result.IsValid then
                        ""
                    else
                        result.Details
                        |> Seq.filter (fun d -> not d.IsValid && not (isNull d.Errors))
                        |> Seq.collect (fun d -> d.Errors |> Seq.map (fun kv -> $"{d.InstanceLocation}: {kv.Value}"))
                        |> String.concat "\n"

                Expect.isTrue result.IsValid $"schema errors:\n{errors}"

            testCase "the schema check can fail: an invalid log is rejected"
            <| fun () ->
                let invalid =
                    """{ "version": "2.1.0", "runs": [ { "tool": { "driver": { } }, "results": [] } ] }"""

                Expect.isFalse
                    (schema.Value.Evaluate(System.Text.Json.JsonDocument.Parse(invalid).RootElement).IsValid)
                    "driver.name is required"

            testCase "write then read returns the same findings"
            <| fun () ->
                match Sarif.read (Sarif.write [ sampleRun ]) with
                | Ok [ run ] ->
                    Expect.equal run.ToolName "change-guard" "tool"
                    Expect.equal run.Findings sampleRun.Findings "findings round-trip"
                    Expect.equal (run.Rules |> List.map (fun r -> r.Id)) [ "CG001"; "CG010" ] "rules"
                    Expect.equal run.Rules[0].HelpText (Some "Remove the suppression and fix the warning.") "help text"
                | other -> failtestf "%A" other

            testCase "paths with %, spaces, #, ? and Unicode round-trip and are written as valid URI references"
            <| fun () ->
                let names = [ "a%20b.txt"; "dir with space/x#1?.cs"; "café/日本.fs"; "a%2e%2e/x" ]

                let run =
                    { sampleRun with
                        Findings =
                            names
                            |> List.map (fun n -> finding "CG010" Severity.Warning (Some(fileLocation n)) Map.empty)
                    }

                let json = Sarif.write [ run ]

                for n in names do
                    Expect.isFalse (json.Contains($"\"{n}\"")) $"raw path {n} is encoded"

                match Sarif.read json with
                | Ok [ back ] ->
                    Expect.equal (back.Findings |> List.map (fun f -> f.Location.Value.Path)) names "decoded back"
                | other -> failtestf "%A" other

            testCase "read tolerates missing optional parts"
            <| fun () ->
                let minimal =
                    """{ "runs": [ { "tool": { "driver": { "name": "x", "rules": [ { "id": "R1", "defaultConfiguration": { "level": "error" } } ] } },
                     "results": [ { "ruleIndex": 0, "message": { "markdown": "md" } }, { "ruleId": "R2", "level": "none" } ] } ] }"""

                match Sarif.read minimal with
                | Ok [ run ] ->
                    match run.Findings with
                    | [ a; b ] ->
                        Expect.equal
                            (a.RuleId, a.Severity, a.Message, a.Location)
                            ("R1", Severity.Error, "md", None)
                            "defaults from rule"

                        Expect.equal
                            (b.RuleId, b.Severity, b.Message, b.Fingerprint)
                            ("R2", Severity.Note, "", "")
                            "none → note"
                    | other -> failtestf "%A" other
                | other -> failtestf "%A" other

            testCase "read prefers the agentGates partial fingerprint, else any fingerprint"
            <| fun () ->
                let json =
                    """{ "runs": [ { "tool": { "driver": { "name": "x" } }, "results": [
                       { "ruleId": "A", "partialFingerprints": { "other/v1": "o", "agentGates/v1": "ag" } },
                       { "ruleId": "B", "partialFingerprints": { "other/v1": "o" } } ] } ] }"""

                match Sarif.read json with
                | Ok [ run ] ->
                    Expect.equal (run.Findings |> List.map (fun f -> f.Fingerprint)) [ "ag"; "o" ] "fingerprints"
                | other -> failtestf "%A" other

            testCase "malformed SARIF is an error, not an exception"
            <| fun () ->
                Expect.isError (Sarif.read "{ not json") "not JSON"
                Expect.isError (Sarif.read """{ "version": "2.1.0" }""") "no runs"
        ]
