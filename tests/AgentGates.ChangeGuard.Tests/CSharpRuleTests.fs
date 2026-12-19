/// For every C# rule: added, pre-existing, moved, duplicated and removed constructs in a real
/// git repository.
module AgentGates.ChangeGuard.Tests.CSharpRuleTests

open System
open Expecto
open AgentGates.Core.Findings
open AgentGates.ChangeGuard.Tests.RuleMatrix

/// Rule, default severity, the line with the construct, and the text the finding points at.
let private cases =
    [
        "CG001", Severity.Error, "#pragma warning disable CS8602", "#pragma"
        "CG002", Severity.Error, "    [SuppressMessage(\"Style\", \"IDE0001\")] void S() { }", "SuppressMessage"
        "CG010", Severity.Warning, "    string N(string? s) => s!;", "!;"
        "CG011", Severity.Warning, "    dynamic D() => 1;", "dynamic"
        "CG012", Severity.Error, "    int R(Task<int> t) => t.Result;", "Result;"
        "CG013", Severity.Error, "    async void V() { await Task.Yield(); }", "async"
        "CG014", Severity.Error, "    void E() { try { } catch { } }", "catch"
        "CG015", Severity.Warning, "#nullable disable", "#nullable"
    ]

let private file (body: string list) =
    String.Join(
        "\n",
        [ "namespace N;"; "public class C"; "{"; "    void Before() { }" ]
        @ body
        @ [ "}"; "" ]
    )

/// Line of the first body line in `file`.
let private bodyLine = 5

[<Tests>]
let scenarioTests =
    matrix
        {
            Name = "C# rules"
            Extension = ".cs"
            File = file
            BodyLine = bodyLine
            Unrelated = "    int Unrelated() => 1;"
        }
        cases

let private change = RuleMatrix.change "src/A.cs"

[<Tests>]
let detailTests =
    testList
        "New occurrences"
        [
            testCase "the fingerprint is unchanged when ten lines are inserted above"
            <| fun () ->
                let construct = [ "    string N(string? s) => s!;" ]
                let inserted = List.replicate 10 "    // line"
                let before = change (file []) (file construct) |> List.exactlyOne
                let after = change (file []) (file (inserted @ construct)) |> List.exactlyOne
                Expect.equal after.Fingerprint before.Fingerprint "fingerprint"
                Expect.equal (startLine after) (startLine before + 10) "the line did move"

            testCase "adding a code to an existing pragma reports only the new code"
            <| fun () ->
                let f =
                    change "#pragma warning disable CS1\n" "#pragma warning disable CS1, CS2\n"
                    |> List.exactlyOne

                Expect.stringContains f.Message "CS0002" "names the new code"

            testCase "removing a code from a pragma reports nothing"
            <| fun () ->
                Expect.isEmpty
                    (change "#pragma warning disable CS1, CS2\n" "#pragma warning disable CS1\n")
                    "no findings"

            testCase "emptying a catch block by deleting its body is reported"
            <| fun () ->
                // The diff only removes a line, so the catch is on no added line.
                let source body =
                    file (
                        [
                            "    void E()"
                            "    {"
                            "        try { F(); }"
                            "        catch (Exception)"
                            "        {"
                        ]
                        @ body
                        @ [ "        }"; "    }" ]
                    )

                let f = change (source [ "            Log();" ]) (source []) |> List.exactlyOne
                Expect.equal (f.RuleId, startLine f) ("CG014", bodyLine + 3) "the catch"

            testCase "emptying one catch does not report empty catches that were already there"
            <| fun () ->
                let old = "    void Old() { try { } catch { } }"

                let source body =
                    file ([ old; "    void E() { try { }"; "    catch {" ] @ body @ [ "    } }"; old ])

                let found = change (source [ "Log();" ]) (source []) |> List.map startLine
                Expect.equal found [ bodyLine + 2 ] "only the emptied one"

            testCase "adding ! inside a multi-line expression points at the operator's line"
            <| fun () ->
                let source bang =
                    file [ "    int M() => a"; "        .B()" + bang; "        .C();" ]

                let f = change (source "") (source "!") |> List.exactlyOne
                Expect.equal (startLine f) (bodyLine + 1) "operator line"
        ]
