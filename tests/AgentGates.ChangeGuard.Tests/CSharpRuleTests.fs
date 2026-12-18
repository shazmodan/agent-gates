/// For every C# rule: added, pre-existing, moved, duplicated and removed constructs in a real
/// git repository.
module AgentGates.ChangeGuard.Tests.CSharpRuleTests

open System
open System.IO
open Expecto
open AgentGates.Core.Findings
open AgentGates.ChangeGuard
open AgentGates.TestSupport.FixtureRepo

let analyze (repo: FixtureRepo) (head: string option) : Finding list =
    match Collect.run Rules.scannerFor (repo.Open()) "main" head |> Async.RunSynchronously with
    | Ok changes -> Rules.evaluate changes
    | Error e -> failtestf "collect failed: %s" (Collect.describe e)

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

/// The bodies of A.cs and B.cs; None when the file does not exist.
type private Version = string list option * string list option

/// A scenario for all rules at once: each rule has its own directory, and every rule's findings
/// are checked separately. `build` returns the base and head versions for a construct.
let private scenario (build: string -> Version * Version) =
    lazy
        (use repo = FixtureRepo.Create()

         let write (pick: Version * Version -> Version) =
             for (rule, _, line, _) in cases do
                 let a, b = pick (build line)

                 for (name, content) in [ "A.cs", a; "B.cs", b ] do
                     let path = $"src/{rule}/{name}"

                     match content with
                     | Some body -> repo.Write(path, file body)
                     | None when File.Exists(repo.FullPath path) -> repo.Delete path
                     | None -> ()

         write fst
         repo.Commit "base" |> ignore
         write snd
         analyze repo None)

let private unrelated = "    int Unrelated() => 1;"

let private added = scenario (fun l -> (Some [], None), (Some [ l ], None))

let private untouched =
    scenario (fun l -> (Some [ l ], None), (Some [ unrelated; l; unrelated ], None))

let private moved = scenario (fun l -> (Some [ l ], Some []), (Some [], Some [ l ]))

let private duplicated =
    scenario (fun l -> (Some [ l ], None), (Some [ l ], Some [ unrelated; l ]))

let private removed = scenario (fun l -> (Some [ l ], None), (Some [], None))

let private findingsOf rule (result: Lazy<Finding list>) =
    result.Value |> List.filter (fun f -> f.RuleId = rule)

[<Tests>]
let scenarioTests =
    testList
        "C# rules"
        [
            for (rule, severity, line, anchor) in cases do
                testList
                    rule
                    [
                        testCase "added: one finding at the construct"
                        <| fun () ->
                            let f = findingsOf rule added |> List.exactlyOne
                            let l = Option.get f.Location
                            Expect.equal f.Severity severity "severity"
                            Expect.equal l.Path $"src/{rule}/A.cs" "path"

                            Expect.equal
                                (l.StartLine, l.StartColumn)
                                (bodyLine, line.IndexOf(anchor, StringComparison.Ordinal) + 1)
                                "position"

                        testCase "pre-existing and untouched: nothing"
                        <| fun () -> Expect.isEmpty (findingsOf rule untouched) "no findings"

                        testCase "moved to another file: nothing"
                        <| fun () -> Expect.isEmpty (findingsOf rule moved) "no findings"

                        testCase "duplicated: one finding at the copy"
                        <| fun () ->
                            let f = findingsOf rule duplicated |> List.exactlyOne
                            let l = Option.get f.Location
                            Expect.equal (l.Path, l.StartLine) ($"src/{rule}/B.cs", bodyLine + 1) "the copy"

                        testCase "removed: nothing"
                        <| fun () -> Expect.isEmpty (findingsOf rule removed) "no findings"
                    ]
        ]

/// Findings for one file with the given base and head content.
let private change (baseText: string) (headText: string) =
    use repo = FixtureRepo.Create()
    repo.Write("src/A.cs", baseText)
    repo.Commit "base" |> ignore
    repo.Write("src/A.cs", headText)
    analyze repo None

let private startLine (f: Finding) = (Option.get f.Location).StartLine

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
