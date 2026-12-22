module AgentGates.Gate.Tests.ReportTests

open System
open System.IO
open System.Text.Json
open Expecto
open AgentGates.Core
open AgentGates.Core.Findings
open AgentGates.Gate
open AgentGates.Gate.Step
open AgentGates.Gate.Classify
open AgentGates.Gate.Report

let private finding rule severity path line message : Finding =
    {
        Tool = "arch-rules"
        RuleId = rule
        Severity = severity
        Message = message
        Location =
            Some
                { fileLocation path with
                    StartLine = line
                    StartColumn = min line 5
                    EndLine = line
                }
        Fingerprint = rule + path
        Properties = Map.empty
    }

let private steps: StepResult list =
    [
        {
            Id = "arch"
            Outcome = Finished
            Findings =
                [
                    finding "A2" Severity.Warning "src/B.cs" 9 "a new warning"
                    finding "A1" Severity.Error "src/Å.cs" 12 "a \"quoted\" <new> error\u0007\nnext"
                    finding "A1" Severity.Error "src/A.cs" 0 "about the file"
                    finding "A3" Severity.Note "src/A.cs" 3 "for information"
                    finding "A1" Severity.Error "src/Old.cs" 1 "an old error"
                    { finding "A1" Severity.Error "" 0 "without a place" with
                        Location = None
                    }
                ]
            Rules =
                [
                    {
                        Id = "A1"
                        ShortDescription = Some "Layers"
                        HelpText = Some("Move the type\nto the domain layer. " + String('x', 400))
                    }
                    {
                        Id = "A2"
                        ShortDescription = None
                        HelpText = Some " "
                    }
                ]
            Unplaced = 1
            FailOn = None
            Duration = TimeSpan.FromSeconds 1.25
        }
        { failed "licenses" "'x' ended with exit code 3" [ "first line"; "second line" ] with
            Duration = TimeSpan.FromSeconds 12.5
        }
        { failed "later" "" [] with
            Outcome = Skipped "'licenses' failed"
        }
    ]

let private reportOf steps maxFindings : GateReport =
    let changes = changesOf false [] [ "src/A.cs"; "src/B.cs"; "src/Å.cs" ]

    {
        Mode = Config.Fast
        BaseSha = "4f2a91c0000000000000000000000000000000ab"
        Classification = withoutBaseline
        Steps = steps
        Findings = classify (byLines changes) steps
        MaxFindings = maxFindings
    }

let private passing =
    [
        { failed "arch" "" [] with
            Outcome = Finished
            Findings = [ finding "A3" Severity.Note "src/A.cs" 3 "for information" ]
        }
    ]

/// Compares with a file in golden/; what the tool gave is next to the tests, for replacing the file by hand.
let private golden (name: string) (actual: string) =
    let rec find (directory: string) =
        let file = Path.Combine(directory, "tests", "AgentGates.Gate.Tests", "golden", name)

        if File.Exists file then
            file
        else
            match Path.GetDirectoryName directory with
            | null -> failtest $"there is no golden/{name}"
            | parent -> find parent

    File.WriteAllText(Path.Combine(AppContext.BaseDirectory, name + ".actual"), actual)
    (File.ReadAllText(find AppContext.BaseDirectory)).ReplaceLineEndings "\n"

[<Tests>]
let tests =
    testList
        "Reports"
        [
            for name, actual in
                [
                    "fail.agent.json", agent (reportOf steps 2)
                    "fail.txt", text (reportOf steps 2)
                    "pass.agent.json", agent (reportOf passing 50)
                    "pass.txt", text (reportOf passing 50)
                    "fail.md", markdown (reportOf steps 2)
                    "pass.md", markdown (reportOf passing 50)
                ] do
                testCase $"golden file {name}"
                <| fun () -> Expect.equal actual (golden name actual) name

            testCase "text of tools is only text in markdown"
            <| fun () ->
                let message = "| ![x](http://e.com) <img src=x> `a` www.e.com @user #1 [l](j)\n# h"

                let bad = finding "R|1" Severity.Error "src/A.cs" 1 message

                let step =
                    { failed "s" "broken | <b>" [] with
                        Findings = [ bad ]
                    }

                let page = markdown (reportOf [ step ] 50)
                let line = page.Split '\n' |> Array.find _.StartsWith("- **")

                for c in "|<>`@[]!" do
                    Expect.isFalse (line.Contains c) $"{c}"

                Expect.isFalse (line.Contains "www." || line.Contains "http:") "no link"
                Expect.isFalse (page.Contains "<b>") "no HTML"
                Expect.stringContains line "R&#124;1** src/A.cs, line 1" "readable when shown"

            testCase "code that a step left out is named, not only counted"
            <| fun () ->
                let leftOut =
                    { finding "A3" Severity.Note "src/Left.cs" 0 "nobody looked at it" with
                        Properties = Map.ofList [ "gate.leftOut", "true" ]
                    }

                let step =
                    { steps.Head with
                        Findings = [ leftOut; finding "A3" Severity.Note "src/Other.cs" 0 "for information" ]
                        FailOn = Some Severity.Warning
                    }

                let report = reportOf [ step ] 50
                Expect.isTrue (passes report) "it does not fail"

                for name, text in [ "agent", agent report; "text", text report; "markdown", markdown report ] do
                    Expect.stringContains text "src/Left.cs" name
                    Expect.stringContains text "nobody looked at it" name
                    Expect.isFalse (text.Contains "src/Other.cs") $"{name}: the other note is only counted"

            testCase "a failed step fails the gate without a finding"
            <| fun () ->
                let report = reportOf [ failed "a" "broken" [] ] 50
                Expect.isFalse (passes report) "fails"
                use json = JsonDocument.Parse(agent report)
                Expect.equal (json.RootElement.GetProperty("result").GetString()) "fail" "result"

            testCase "findings are only gone when the step could do its work"
            <| fun () ->
                let gone = finding "A1" Severity.Error "src/A.cs" 1 "gone"

                let classesOf outcome =
                    [
                        { steps[0] with
                            Findings = []
                            Outcome = outcome
                        }
                    ]
                    |> classifyAll (fun _ _ -> [ gone, Fixed ])
                    |> List.map _.Class

                Expect.equal (classesOf Finished) [ Fixed ] "it did"
                Expect.isEmpty (classesOf (Failed("broken", []))) "it failed"
                Expect.isEmpty (classesOf (Skipped "x")) "it was skipped"

            testCase "a hint has at most 300 characters, and no half of one"
            <| fun () ->
                let withHint (help: string) =
                    let arch = steps[0]

                    let report =
                        reportOf
                            [
                                { arch with
                                    Rules =
                                        [
                                            {
                                                Id = "A1"
                                                ShortDescription = None
                                                HelpText = Some help
                                            }
                                        ]
                                }
                            ]
                            50

                    (report.Findings |> List.find (fun c -> c.Finding.RuleId = "A1")).Fix

                let a = String('a', 300)
                Expect.equal (withHint a) (Some a) "300"
                Expect.equal (withHint (a + "b")) (Some(String('a', 299) + "…")) "301"
                let pair = String('a', 298) + "\U0001F600" + "bc"
                Expect.equal (withHint pair) (Some(String('a', 298) + "…")) "a pair of surrogates"

            testCase "a very long message is cut"
            <| fun () ->
                let long = finding "A1" Severity.Error "src/A.cs" 1 (String('m', 5000))

                let report = reportOf [ { steps[0] with Findings = [ long ] } ] 50

                for text in [ text report; agent report ] do
                    Expect.stringContains text (String('m', 1999) + "…") "cut"
                    Expect.isFalse (text.Contains(String('m', 2000))) "not more"

            testCase "a step that only looks at the change has new findings, and failOn says which fail"
            <| fun () ->
                let placeless severity =
                    { finding "CG1" severity "" 0 "m" with
                        Location = None
                    }

                let count failOn =
                    let report =
                        reportOf
                            [
                                { steps[0] with
                                    Findings =
                                        [
                                            placeless Severity.Error
                                            finding "CG2" Severity.Warning "src/Old.cs" 1 "m"
                                            placeless Severity.Note
                                        ]
                                    // Its findings are new wherever they are, so this is no number of old ones.
                                    Unplaced = 1
                                    FailOn = Some failOn
                                }
                            ]
                            50

                    use json = JsonDocument.Parse(agent report)
                    let counts = json.RootElement.GetProperty "counts"

                    [ "regressions"; "legacy"; "notes"; "withoutPlace"; "unplaced" ]
                    |> List.map (fun name -> counts.GetProperty(name).GetInt32())

                Expect.equal (count Severity.Error) [ 1; 0; 2; 0; 0 ] "errors"
                Expect.equal (count Severity.Warning) [ 2; 0; 1; 0; 0 ] "warnings too"

            testCase "SARIF has every finding with its class and step"
            <| fun () ->
                let runs = Expect.wantOk (Sarif.read (sarif (reportOf steps 0))) "readable"

                let found =
                    runs
                    |> List.collect _.Findings
                    |> List.map (fun f -> f.RuleId, f.Properties["gateClass"], f.Properties["gateStep"])
                    |> List.countBy id
                    |> List.sort

                Expect.equal
                    found
                    [
                        ("A1", "legacy", "arch"), 2
                        ("A1", "new", "arch"), 2
                        ("A2", "new", "arch"), 1
                        ("A3", "new", "arch"), 1
                    ]
                    "findings"
        ]
