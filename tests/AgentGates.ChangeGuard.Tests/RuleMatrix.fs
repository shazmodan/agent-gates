/// The scenarios every rule is tested with, in a real git repository: added, pre-existing, moved,
/// duplicated and removed constructs.
module AgentGates.ChangeGuard.Tests.RuleMatrix

open System
open System.IO
open Expecto
open AgentGates.Core.Findings
open AgentGates.ChangeGuard
open AgentGates.TestSupport.FixtureRepo

let analyze (repo: FixtureRepo) (head: string option) : Finding list =
    match
        Collect.run Settings.defaults Rules.scannerFor (repo.Open()) "main" head
        |> Async.RunSynchronously
    with
    | Ok changes -> Rules.evaluate changes
    | Error e -> failtestf "collect failed: %s" (Collect.describe e)

let startLine (f: Finding) = (Option.get f.Location).StartLine

/// Findings for one file with the given base and head content.
let change (path: string) (baseText: string) (headText: string) : Finding list =
    use repo = FixtureRepo.Create()
    repo.Write(path, baseText)
    repo.Commit "base" |> ignore
    repo.Write(path, headText)
    analyze repo None

/// How to write test files in a language.
type Language =
    {
        /// The name of the test list.
        Name: string
        Extension: string
        /// A file with the given lines in its body.
        File: string list -> string
        /// The line of the first body line in `File`.
        BodyLine: int
        /// A body line that no rule reports.
        Unrelated: string
    }

/// The bodies of the files A and B; None when the file does not exist.
type private Version = string list option * string list option

/// Tests for the cases: rule, default severity, the line with the construct, and the text the
/// finding points at.
let matrix (language: Language) (cases: (string * Severity * string * string) list) : Test =
    let nameA = "A" + language.Extension
    let nameB = "B" + language.Extension

    /// A scenario for all rules at once: each rule has its own directory, and every rule's findings
    /// are checked separately. `build` returns the base and head versions for a construct.
    let scenario (build: string -> Version * Version) =
        lazy
            (use repo = FixtureRepo.Create()

             let write (pick: Version * Version -> Version) =
                 for (rule, _, line, _) in cases do
                     let a, b = pick (build line)

                     for (name, content) in [ nameA, a; nameB, b ] do
                         let path = $"src/{rule}/{name}"

                         match content with
                         | Some body -> repo.Write(path, language.File body)
                         | None when File.Exists(repo.FullPath path) -> repo.Delete path
                         | None -> ()

             write fst
             repo.Commit "base" |> ignore
             write snd
             analyze repo None)

    let unrelated = language.Unrelated

    let added = scenario (fun l -> (Some [], None), (Some [ l ], None))

    let untouched =
        scenario (fun l -> (Some [ l ], None), (Some [ unrelated; l; unrelated ], None))

    let moved = scenario (fun l -> (Some [ l ], Some []), (Some [], Some [ l ]))

    let duplicated =
        scenario (fun l -> (Some [ l ], None), (Some [ l ], Some [ unrelated; l ]))

    let removed = scenario (fun l -> (Some [ l ], None), (Some [], None))

    let findingsOf rule (result: Lazy<Finding list>) =
        result.Value |> List.filter (fun f -> f.RuleId = rule)

    testList
        language.Name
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
                            Expect.equal l.Path $"src/{rule}/{nameA}" "path"

                            Expect.equal
                                (l.StartLine, l.StartColumn)
                                (language.BodyLine, line.IndexOf(anchor, StringComparison.Ordinal) + 1)
                                "position"

                        testCase "pre-existing and untouched: nothing"
                        <| fun () -> Expect.isEmpty (findingsOf rule untouched) "no findings"

                        testCase "moved to another file: nothing"
                        <| fun () -> Expect.isEmpty (findingsOf rule moved) "no findings"

                        testCase "duplicated: one finding at the copy"
                        <| fun () ->
                            let f = findingsOf rule duplicated |> List.exactlyOne
                            let l = Option.get f.Location
                            Expect.equal (l.Path, l.StartLine) ($"src/{rule}/{nameB}", language.BodyLine + 1) "the copy"

                        testCase "removed: nothing"
                        <| fun () -> Expect.isEmpty (findingsOf rule removed) "no findings"
                    ]
        ]
