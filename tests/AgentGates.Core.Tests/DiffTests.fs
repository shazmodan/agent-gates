module AgentGates.Core.Tests.DiffTests

open System
open Expecto
open FsCheck
open AgentGates.Core
open AgentGates.Core.Diff
open AgentGates.TestSupport.FixtureRepo

let private parseOk text =
    match parse text with
    | Ok changes -> changes
    | Error e -> failtestf "parse failed: %s" e

let private single text = parseOk text |> List.exactlyOne

/// Per base line: how many new lines to insert before it, and what happens to the line.
type LineOp =
    | Keep
    | Remove
    | Replace

type EditScript =
    {
        BaseLineCount: int
        Ops: (int * LineOp) list
        TrailingInserts: int
        Crlf: bool
    }

let private editScriptGen =
    gen {
        let! count = Gen.choose (0, 30)

        let! ops =
            Gen.listOfLength
                count
                (Gen.zip
                    (Gen.frequency [ 6, Gen.constant 0; 1, Gen.choose (1, 3) ])
                    (Gen.frequency [ 5, Gen.constant Keep; 2, Gen.constant Remove; 2, Gen.constant Replace ]))

        let! trailing = Gen.frequency [ 3, Gen.constant 0; 1, Gen.choose (1, 3) ]
        let! crlf = Gen.elements [ false; true ]

        return
            {
                BaseLineCount = count
                Ops = ops
                TrailingInserts = trailing
                Crlf = crlf
            }
    }

/// Applies the script to unique lines; returns base text, head text and the expected line sets.
let private apply (script: EditScript) =
    let mutable fresh = 0

    let newLine () =
        fresh <- fresh + 1
        $"new line {fresh}"

    let baseLines = [ for i in 1 .. script.BaseLineCount -> $"base line {i}" ]
    let head = Collections.Generic.List<string>()
    let added = Collections.Generic.HashSet<int>()
    let removed = Collections.Generic.HashSet<int>()

    let insert () =
        head.Add(newLine ())
        added.Add head.Count |> ignore

    script.Ops
    |> List.iteri (fun i (inserts, op) ->
        for _ in 1..inserts do
            insert ()

        match op with
        | Keep -> head.Add baseLines[i]
        | Remove -> removed.Add(i + 1) |> ignore
        | Replace ->
            removed.Add(i + 1) |> ignore
            insert ())

    for _ in 1 .. script.TrailingInserts do
        insert ()

    let nl = if script.Crlf then "\r\n" else "\n"

    let join (ls: string seq) =
        ls |> Seq.map (fun l -> l + nl) |> String.concat ""

    join baseLines, join head, Set.ofSeq added, Set.ofSeq removed

[<Tests>]
let tests =
    testList
        "Diff"
        [
            testCase "parses a modified file with omitted and zero hunk counts"
            <| fun () ->
                let text =
                    "diff --git a/src/a.fs b/src/a.fs\nindex 1..2 100644\n--- a/src/a.fs\n+++ b/src/a.fs\n@@ -3 +3 @@\n-x\n+y\n@@ -10,0 +11,2 @@\n+p\n+q\n@@ -20,2 +22,0 @@\n-r\n-s\n"

                let fc = single text
                Expect.equal fc.Path "src/a.fs" "path"
                Expect.equal fc.Status Modified "status"
                Expect.equal fc.AddedLines (set [ 3; 11; 12 ]) "added"
                Expect.equal fc.RemovedLines (set [ 3; 20; 21 ]) "removed"

            testCase "parses added and deleted files"
            <| fun () ->
                let text =
                    "diff --git a/n.txt b/n.txt\nnew file mode 100644\nindex 0..1\n--- /dev/null\n+++ b/n.txt\n@@ -0,0 +1,2 @@\n+a\n+b\ndiff --git a/d.txt b/d.txt\ndeleted file mode 100644\nindex 1..0\n--- a/d.txt\n+++ /dev/null\n@@ -1 +0,0 @@\n-a\n"

                match parseOk text with
                | [ n; d ] ->
                    Expect.equal (n.Path, n.Status, n.AddedLines) ("n.txt", Added, set [ 1; 2 ]) "added file"
                    Expect.equal (d.Path, d.Status, d.RemovedLines) ("d.txt", Deleted, set [ 1 ]) "deleted file"
                | other -> failtestf "%A" other

            testCase "parses a rename with and without content changes"
            <| fun () ->
                let text =
                    "diff --git a/old.txt b/new.txt\nsimilarity index 100%\nrename from old.txt\nrename to new.txt\ndiff --git a/o2 b/n2\nsimilarity index 80%\nrename from o2\nrename to n2\nindex 1..2 100644\n--- a/o2\n+++ b/n2\n@@ -2 +2 @@\n-a\n+b\n"

                match parseOk text with
                | [ r1; r2 ] ->
                    Expect.equal (r1.Path, r1.Status) ("new.txt", Renamed "old.txt") "pure rename"
                    Expect.isEmpty r1.AddedLines "no lines"

                    Expect.equal
                        (r2.Path, r2.Status, r2.AddedLines)
                        ("n2", Renamed "o2", set [ 2 ])
                        "rename with change"
                | other -> failtestf "%A" other

            testCase "marks binary files and gives them no lines"
            <| fun () ->
                let fc =
                    single
                        "diff --git a/img.png b/img.png\nindex 1..2 100644\nBinary files a/img.png and b/img.png differ\n"

                Expect.equal (fc.Path, fc.IsBinary, fc.AddedLines.IsEmpty) ("img.png", true, true) "binary"

            testCase "ignores no-newline markers and CRLF content"
            <| fun () ->
                let fc =
                    single
                        "diff --git a/w.txt b/w.txt\n--- a/w.txt\n+++ b/w.txt\n@@ -1 +1 @@\r\n-a\r\n\\ No newline at end of file\n+b\r\n\\ No newline at end of file\n"

                Expect.equal (fc.AddedLines, fc.RemovedLines) (set [ 1 ], set [ 1 ]) "lines"

            testCase "content lines that look like file headers inside a hunk are content"
            <| fun () ->
                let fc =
                    single
                        "diff --git a/q.sql b/q.sql\n--- a/q.sql\n+++ b/q.sql\n@@ -1 +1 @@\n--- old comment\n+++ new comment\n"

                Expect.equal fc.Path "q.sql" "path unchanged by content"

            testCase "decodes quoted paths with octal escapes, spaces and quotes"
            <| fun () ->
                let text =
                    "diff --git \"a/caf\\303\\251 \\\"x\\\".txt\" \"b/caf\\303\\251 \\\"x\\\".txt\"\nnew file mode 100644\n--- /dev/null\n+++ \"b/caf\\303\\251 \\\"x\\\".txt\"\n@@ -0,0 +1 @@\n+a\n"

                Expect.equal (single text).Path "café \"x\".txt" "decoded"

            testCase "binary file with spaces in its unquoted name is found from the header"
            <| fun () ->
                let fc =
                    single
                        "diff --git a/my file.bin b/my file.bin\nnew file mode 100644\nBinary files /dev/null and b/my file.bin differ\n"

                Expect.equal (fc.Path, fc.Status) ("my file.bin", Added) "header path"

            testCase "a hunk header with out-of-range numbers is an error, not an exception"
            <| fun () ->
                let text = "diff --git a/x b/x\n--- a/x\n+++ b/x\n@@ -1 +99999999999 @@\n+a\n"
                Expect.isError (parse text) "overflow"

            testCase "a diff describing more than MaxChangedLines lines is refused"
            <| fun () ->
                let text =
                    $"diff --git a/x b/x\n--- /dev/null\n+++ b/x\n@@ -0,0 +1,{MaxChangedLines + 1} @@\n"

                Expect.isError (parse text) "too large"

            testCase "unquotePath leaves plain paths alone"
            <| fun () -> Expect.equal (unquotePath "a/b c.txt") "a/b c.txt" "plain"

            testCase "parse of real git output reproduces the edited line numbers (200 random edits)"
            <| fun () ->
                // One file per edit in a single commit: git runs once for all edits, not for each of them.
                let edits = 200
                use fx = FixtureRepo.Create()
                let path i = $"edited file {i}.txt"

                let property =
                    Prop.forAll (Arb.fromGen (Gen.listOfLength edits editScriptGen)) (fun scripts ->
                        let files = scripts |> List.mapi (fun i script -> path i, script, apply script)

                        for (path, _, (baseText, _, _, _)) in files do
                            fx.Write(path, baseText)

                        let baseSha = fx.Commit "base"

                        for (path, _, (_, headText, _, _)) in files do
                            fx.Write(path, headText)

                        let diff =
                            match Git.unifiedDiff (fx.Open()) baseSha None [] |> Async.RunSynchronously with
                            | Ok d -> d
                            | Error e -> failwith (Git.describe e)

                        let changes = parseOk diff |> List.map (fun fc -> string fc.Path, fc)
                        let byPath = Map.ofList changes
                        Expect.equal byPath.Count changes.Length "each file is listed once"

                        // A file is listed exactly when its edit changes something.
                        let expectedPaths =
                            files
                            |> List.filter (fun (_, _, (_, _, added, removed)) ->
                                not (added.IsEmpty && removed.IsEmpty))
                            |> List.map (fun (path, _, _) -> path)

                        Expect.equal (Set.ofSeq byPath.Keys) (Set.ofList expectedPaths) "changed files"

                        for (path, script, (_, _, expectedAdded, expectedRemoved)) in files do
                            match Map.tryFind path byPath with
                            | Some fc ->
                                Expect.equal fc.Status Modified path

                                Expect.equal
                                    (fc.AddedLines, fc.RemovedLines)
                                    (expectedAdded, expectedRemoved)
                                    $"%A{script}"
                            | None -> ())

                Check.One(
                    { Config.QuickThrowOnFailure with
                        MaxTest = 1
                    },
                    property
                )
        ]
