module AgentGates.ChangeGuard.Tests.ReportTests

open System.Text.Json
open Expecto
open AgentGates.Core.Findings
open AgentGates.ChangeGuard

let private info: Report.ReportInfo =
    {
        Version = "1.2.3"
        Since = "main"
        BaseSha = "4f2a91c0000000000000000000000000000000ab"
        HeadSha = None
        Allowed = 0
    }

let private finding severity rule location message : Finding =
    {
        Tool = "change-guard"
        RuleId = rule
        Severity = severity
        Message = message
        Location = location
        Fingerprint = "0123456789abcdef"
        Properties = Map [ "enclosingSymbol", "N.C" ]
    }

let private at path line column =
    Some
        {
            Path = path
            StartLine = line
            StartColumn = column
            EndLine = line
            EndColumn = column + 3
        }

let private findings =
    [
        finding Severity.Error "CG001" (at "src/A.cs" 42 1) "new suppression: CS8602"
        finding Severity.Warning "CG010" (at "src/B.cs" 7 5) "bad \u001b[31mtext\nsecond line"
        finding Severity.Note "CG000" (Some(fileLocation "src/C.cs")) "skipped"
    ]

[<Tests>]
let tests =
    testList
        "Report"
        [
            testCase "text: one sanitized line per finding, then a summary"
            <| fun () ->
                let expected =
                    "✗ CG001 src/A.cs:42:1  new suppression: CS8602\n"
                    + "⚠ CG010 src/B.cs:7:5  bad [31mtext second line\n"
                    + "ℹ CG000 src/C.cs  skipped\n"
                    + "1 error, 1 warning, 1 note (base 4f2a91c = merge-base of main)\n"

                Expect.equal (Report.text true info findings) expected "text"

            testCase "text: ASCII markers"
            <| fun () ->
                let lines = (Report.text false info findings).Split '\n'
                Expect.equal (lines |> Array.truncate 3 |> Array.map Seq.head) [| 'E'; 'W'; 'N' |] "markers"

            testCase "text: no findings"
            <| fun () ->
                Expect.equal
                    (Report.text true info [])
                    "0 errors, 0 warnings, 0 notes (base 4f2a91c = merge-base of main)\n"
                    "summary only"

            testCase "json: findings, base, head and summary"
            <| fun () ->
                use doc = JsonDocument.Parse(Report.json info findings)
                let root = doc.RootElement
                let str (e: JsonElement) (name: string) = e.GetProperty(name).GetString()
                Expect.equal (str root "tool") "change-guard" "tool"
                Expect.equal (str root "version") "1.2.3" "version"
                Expect.equal (str root "base") info.BaseSha "base"
                Expect.equal (str root "head") "working-tree" "head"
                let items = root.GetProperty("findings").EnumerateArray() |> List.ofSeq
                Expect.equal (items |> List.map (fun i -> str i "ruleId")) [ "CG001"; "CG010"; "CG000" ] "rules"
                Expect.equal (str items[0] "tool") "change-guard" "tool of a finding"
                Expect.equal (str items[0] "severity") "error" "severity"
                Expect.equal (str items[0] "fingerprint") "0123456789abcdef" "fingerprint"
                let location = items[0].GetProperty "location"
                Expect.equal (str location "path") "src/A.cs" "path"
                Expect.equal (location.GetProperty("startLine").GetInt32()) 42 "line"
                Expect.equal (str (items[0].GetProperty "properties") "enclosingSymbol") "N.C" "properties"

                let count (name: string) =
                    root.GetProperty("summary").GetProperty(name).GetInt32()

                Expect.equal (count "errors", count "warnings", count "notes") (1, 1, 1) "summary"
        ]
