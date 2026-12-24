module AgentGates.Core.Tests.GitTests

open System
open System.IO
open Expecto
open AgentGates.Core
open AgentGates.TestSupport.FixtureRepo

let private sync a = Async.RunSynchronously a

let private ok what result =
    match result with
    | Ok v -> v
    | Error e -> failtestf "%s: %s" what (Git.describe e)

let private rp (s: string) =
    match Paths.repoPath s with
    | Ok p -> p
    | Error e -> failtestf "%A" e

/// Whether the process has ended, a moment after it was stopped.
let private hasEnded (id: int option) =
    match id with
    | None -> failtest "no process was started"
    | Some id ->
        try
            use p = Diagnostics.Process.GetProcessById id
            p.WaitForExit 5000
        with :? ArgumentException ->
            true

/// Runs plain, unhardened git, as a careless tool would (used only to prove the traps work).
let private plainGit (dir: string) (args: string list) =
    Process.run (Process.spec "git" args dir) |> sync |> ignore

[<Tests>]
let tests =
    testList
        "Git"
        [
            testCase "option-like and range refs are rejected with InvalidRef"
            <| fun () ->
                use fx = FixtureRepo.Create()
                fx.Write("a.txt", "a\n")
                fx.Commit "base" |> ignore
                let repo = fx.Open()

                for bad in [ "-x"; "--output=/tmp/x"; "main..HEAD"; "a b"; "" ] do
                    match Git.resolveCommit repo bad |> sync with
                    | Error(Git.InvalidRef r) -> Expect.equal r bad "names the ref"
                    | other -> failtestf "%s: expected InvalidRef, got %A" bad other

                    match Git.mergeBase repo bad "HEAD" |> sync with
                    | Error(Git.InvalidRef _) -> ()
                    | other -> failtestf "%s: expected InvalidRef from mergeBase, got %A" bad other

            testCase "line endings are those that git uses without the hardened runner"
            <| fun () ->
                // Git for Windows has the setting in its system configuration, which is skipped otherwise.
                let plain (fx: FixtureRepo) =
                    let args = [ "config"; "--get"; "core.autocrlf" ]

                    (Process.run (Process.spec "git" args fx.Root)
                     |> sync
                     |> Result.map _.StdOut.Trim())

                use fx = FixtureRepo.Create()
                let repo = fx.Open()

                let hardened args =
                    Git.exec repo args |> sync |> ok "config"

                Expect.equal (hardened [ "config"; "--get"; "core.autocrlf" ] |> _.Trim()) "false" "the repository wins"

                if OperatingSystem.IsWindows() then
                    fx.Git [ "config"; "--unset"; "core.autocrlf" ] |> ignore
                    let repo = fx.Open()

                    let found =
                        match Git.exec repo [ "config"; "--get"; "core.autocrlf" ] |> sync with
                        | Ok value -> value.Trim()
                        | Error _ -> ""

                    Expect.equal (Ok found) (plain fx) "as without it"

            testCase "working trees are made, listed and removed"
            <| fun () ->
                use fx = FixtureRepo.Create()
                fx.Write("a.txt", "a\n")
                let sha = fx.Commit "base"
                let repo = fx.Open()
                let parent = tempDirectory "agent-gates-tree"

                try
                    let path = Path.Combine(parent, "å b")
                    Git.addWorktree repo path sha |> sync |> ok "add"
                    Expect.equal (File.ReadAllText(Path.Combine(path, "a.txt"))) "a\n" "checked out"

                    let names () =
                        Git.worktrees repo |> sync |> ok "list" |> List.map Path.GetFileName

                    Expect.equal (names ()) [ Path.GetFileName fx.Root; "å b" ] "listed"

                    let identity repo =
                        Git.identity repo |> sync |> ok "identity"

                    let tree = Git.openRepo path |> sync |> ok "open"
                    Expect.equal (identity tree) (identity repo) "the same repository"
                    fx.Git [ "worktree"; "lock"; path ] |> ignore
                    deleteTree path
                    Git.removeWorktree repo path |> sync |> ok "remove"
                    Expect.equal (names ()) [ Path.GetFileName fx.Root ] "forgotten"

                    for path, sha in [ "relative", sha; path, "main"; path, "--force" ] do
                        Expect.isError (Git.addWorktree repo path sha |> sync) $"{path} {sha}"
                finally
                    deleteTree parent

            testCase "a ref that does not exist is InvalidRef"
            <| fun () ->
                use fx = FixtureRepo.Create()
                fx.Commit "base" |> ignore

                match Git.resolveCommit (fx.Open()) "no-such-branch" |> sync with
                | Error(Git.InvalidRef "no-such-branch") -> ()
                | other -> failtestf "expected InvalidRef, got %A" other

            testCase "functions report changes, renames, untracked files and file contents"
            <| fun () ->
                use fx = FixtureRepo.Create()
                fx.Write("keep.txt", "1\n2\n3\n")
                fx.Write("old name.txt", "same content here\nline two\nline three\n")
                fx.Write("gone.txt", "x\n")
                let baseSha = fx.Commit "base"
                fx.Git [ "checkout"; "-q"; "-b"; "feature" ] |> ignore
                fx.Write("keep.txt", "1\nTWO\n3\n4\n")
                fx.Git [ "mv"; "old name.txt"; "new name.txt" ] |> ignore
                fx.Delete "gone.txt"
                fx.Write("café.txt", "new\n")
                let repo = fx.Open()

                let mb = Git.mergeBase repo "main" "HEAD" |> sync |> ok "mergeBase"
                Expect.equal mb baseSha "merge-base"

                let changes = Git.nameStatus repo mb None |> sync |> ok "nameStatus"
                let byPath = changes |> List.map (fun c -> c.Path.Value, c) |> Map.ofList
                Expect.equal byPath["keep.txt"].Status 'M' "modified"
                Expect.equal byPath["gone.txt"].Status 'D' "deleted"
                Expect.equal byPath["new name.txt"].Status 'R' "renamed"

                Expect.equal
                    (byPath["new name.txt"].OldPath |> Option.map (fun p -> p.Value))
                    (Some "old name.txt")
                    "old path"

                let untracked = Git.untrackedFiles repo |> sync |> ok "untracked"
                Expect.equal (untracked |> List.map (fun p -> p.Value)) [ "café.txt" ] "untracked, Unicode name intact"

                let diff = Git.unifiedDiff repo mb None [ rp "keep.txt" ] |> sync |> ok "diff"

                let parsed =
                    (match Diff.parse diff with
                     | Ok c -> c
                     | Error e -> failtest e)
                    |> List.exactlyOne

                Expect.equal parsed.AddedLines (set [ 2; 4 ]) "added lines"
                Expect.equal parsed.RemovedLines (set [ 2 ]) "removed lines"

                Expect.equal (Git.showFile repo mb (rp "keep.txt") |> sync |> ok "show") "1\n2\n3\n" "base content"
                Expect.isTrue (Git.isTracked repo (rp "keep.txt") |> sync |> ok "tracked") "tracked"
                Expect.isFalse (Git.isTracked repo (rp "café.txt") |> sync |> ok "untracked") "not tracked"

            testCase "diff output is unaffected by repository diff config (prefixes, relative, hunk merging, colour)"
            <| fun () ->
                use fx = FixtureRepo.Create()
                fx.Write("sub/f.txt", "1\n2\n3\n4\n5\n6\n")
                let b = fx.Commit "base"
                fx.Write("sub/f.txt", "X\n2\n3\n4\n5\nY\n")

                for key, value in
                    [
                        "diff.mnemonicPrefix", "true"
                        "diff.noprefix", "true"
                        "diff.relative", "true"
                        "diff.interHunkContext", "10"
                        "diff.renames", "false"
                        "color.ui", "always"
                    ] do
                    fx.Git [ "config"; key; value ] |> ignore

                let repo = fx.Open()

                match Diff.parse (Git.unifiedDiff repo b None [] |> sync |> ok "diff") with
                | Ok [ fc ] ->
                    Expect.equal fc.Path "sub/f.txt" "path with a/ b/ prefixes stripped"
                    Expect.equal fc.AddedLines (set [ 1; 6 ]) "hunks not merged across unchanged lines"
                    Expect.equal fc.RemovedLines (set [ 1; 6 ]) "removed"
                | other -> failtestf "%A" other

                let names = Git.nameStatus repo b None |> sync |> ok "nameStatus"
                Expect.equal (names |> List.map (fun n -> n.Path.Value)) [ "sub/f.txt" ] "name-status path"

            testCase "a diff of the commit range (head given) works without the working tree"
            <| fun () ->
                use fx = FixtureRepo.Create()
                fx.Write("a.txt", "1\n")
                let b = fx.Commit "base"
                fx.Write("a.txt", "1\n2\n")
                let h = fx.Commit "head"
                fx.Write("a.txt", "dirty working tree\n")
                let repo = fx.Open()

                let changes =
                    match Diff.parse (Git.unifiedDiff repo b (Some h) [] |> sync |> ok "diff") with
                    | Ok c -> c
                    | Error e -> failtest e

                Expect.equal (changes |> List.exactlyOne).AddedLines (set [ 2 ]) "only the commit range"

            testCase "a malicious repository config, attributes and hooks run nothing through Git.*"
            <| fun () ->
                use fx = FixtureRepo.Create()
                let markers = tempDirectory "agent-gates-markers"

                try
                    let marker name =
                        Path.Combine(markers, name).Replace('\\', '/')

                    fx.Write(".gitattributes", "*.txt diff=evil filter=evil\n")
                    fx.Write("a.txt", "one\n")
                    let baseSha = fx.Commit "base"

                    File.AppendAllText(
                        fx.FullPath ".git/config",
                        $"""
[core]
	fsmonitor = "touch '{marker "fsmonitor"}'; false"
[diff]
	external = "touch '{marker "external"}'; true"
[diff "evil"]
	textconv = "touch '{marker "textconv"}'; cat"
[filter "evil"]
	clean = "touch '{marker "filter"}'; cat"
	smudge = "touch '{marker "filter"}'; cat"
"""
                    )

                    let hook = fx.FullPath ".git/hooks/pre-commit"
                    let hookMarker = marker "hook"
                    File.WriteAllText(hook, $"#!/bin/sh\ntouch '{hookMarker}'\n")

                    if not (OperatingSystem.IsWindows()) then
                        File.SetUnixFileMode(
                            hook,
                            UnixFileMode.UserRead ||| UnixFileMode.UserWrite ||| UnixFileMode.UserExecute
                        )

                    fx.Write("a.txt", "two\n")
                    fx.Write("b.txt", "untracked\n")

                    // Every Git.* function, hardened.
                    let repo = fx.Open()
                    let a = rp "a.txt"
                    Git.resolveCommit repo "HEAD" |> sync |> ok "resolveCommit" |> ignore
                    Git.mergeBase repo "main" "HEAD" |> sync |> ok "mergeBase" |> ignore
                    Git.nameStatus repo baseSha None |> sync |> ok "nameStatus" |> ignore
                    Git.unifiedDiff repo baseSha None [ a ] |> sync |> ok "unifiedDiff" |> ignore
                    Git.unifiedDiff repo baseSha None [] |> sync |> ok "unifiedDiff all" |> ignore
                    Git.showFile repo baseSha a |> sync |> ok "showFile" |> ignore
                    Git.untrackedFiles repo |> sync |> ok "untrackedFiles" |> ignore
                    Git.isTracked repo a |> sync |> ok "isTracked" |> ignore
                    Git.exec repo [ "status"; "--porcelain" ] |> sync |> ok "status" |> ignore
                    Git.exec repo [ "add"; "-A" ] |> sync |> ok "add" |> ignore

                    Git.exec repo [ "commit"; "-q"; "-m"; "hardened" ]
                    |> sync
                    |> ok "commit"
                    |> ignore

                    Git.exec repo [ "log"; "-p"; "-1" ] |> sync |> ok "log" |> ignore
                    Git.exec repo [ "show"; "HEAD" ] |> sync |> ok "show" |> ignore
                    Git.exec repo [ "blame"; "--"; "a.txt" ] |> sync |> ok "blame" |> ignore

                    for head in [ None; Some(Git.resolveCommit repo "HEAD" |> sync |> ok "HEAD") ] do
                        Git.listFiles repo head |> sync |> ok "listFiles" |> ignore

                        Git.filesContaining repo head false [ "o" ]
                        |> sync
                        |> ok "filesContaining"
                        |> ignore

                    let fired = Directory.GetFiles markers |> Array.map Path.GetFileName
                    Expect.isEmpty fired (sprintf "no trap fired through the hardened runner, but these did: %A" fired)

                    // Canaries: the same traps do fire through plain git, so the test can fail.
                    fx.Write("a.txt", "three\n")
                    plainGit fx.Root [ "status" ]
                    plainGit fx.Root [ "diff" ]
                    plainGit fx.Root [ "diff"; "--no-ext-diff" ]
                    plainGit fx.Root [ "add"; "-A" ]
                    plainGit fx.Root [ "commit"; "-q"; "-m"; "plain" ]

                    for name in [ "fsmonitor"; "external"; "textconv"; "filter"; "hook" ] do
                        Expect.isTrue
                            (File.Exists(Path.Combine(markers, name)))
                            ("canary: plain git runs the trap " + name)
                finally
                    deleteTree markers

            testCase "files are listed and searched in the working tree and in a commit"
            <| fun () ->
                use fx = FixtureRepo.Create()
                fx.Write(".gitattributes", "*.bin binary\n")
                fx.Write("dir/å b.txt", "one -x $two\n")
                fx.Write("c.bin", "one\000\n")
                let sha = fx.Commit "base"
                fx.Write("dir/å b.txt", "three\n")
                fx.Write("untracked.txt", "one\n")
                let repo = fx.Open()
                let sorted what result = result |> sync |> ok what |> List.sort

                for head in [ None; Some sha ] do
                    Expect.equal
                        (Git.listFiles repo head |> sorted "list")
                        [ ".gitattributes"; "c.bin"; "dir/å b.txt" ]
                        "tracked files"

                let containing head texts =
                    Git.filesContaining repo head false texts |> sorted "search"

                Expect.equal (containing (Some sha) [ "one" ]) [ "c.bin"; "dir/å b.txt" ] "commit"
                Expect.equal (containing None [ "one"; "three" ]) [ "c.bin"; "dir/å b.txt" ] "working tree"
                Expect.equal (containing (Some sha) [ "-x $two" ]) [ "dir/å b.txt" ] "text, not an option or a regex"

                for text, expected in [ "two", [ "dir/å b.txt" ]; "tw", [] ] do
                    let found = Git.filesContaining repo (Some sha) true [ text ] |> sorted "words"
                    Expect.equal found expected "whole words"

                Expect.isEmpty (containing None [ "o.e"; "ONE" ]) "nothing found"

                Expect.equal
                    (Git.filesContainingAnyCase repo None [ "o.e"; "ONE" ] |> sorted "any case")
                    [ "c.bin" ]
                    "whatever the case, and not a regex"

                Expect.isError (Git.filesContaining repo (Some "-O") false [ "one" ] |> sync) "not a commit"

            testCase "a search with untracked files leaves out ignored ones, but not those that are tracked"
            <| fun () ->
                use fx = FixtureRepo.Create()
                fx.Write("kept.log", "one\n")
                fx.Write("a.txt", "One\n")
                fx.Commit "files" |> ignore
                fx.Write(".gitignore", "*.log\nold/\n")
                fx.Write("b.log", "one\n")
                fx.Write("old/c.txt", "one\n")
                fx.Write("new/å d.txt", "ONE\n")
                fx.Write("new/e.txt", "two\n")
                let outside = tempDirectory "agent-gates-outside"

                try
                    // On Windows a link to a file needs a right that most users do not have.
                    if not (OperatingSystem.IsWindows()) then
                        let target = Path.Combine(outside, "target")
                        File.WriteAllText(target, "one\n")
                        File.CreateSymbolicLink(fx.FullPath "link.txt", target) |> ignore

                    let search texts =
                        Git.filesContainingWithUntracked (fx.Open()) texts
                        |> sync
                        |> ok "search"
                        |> List.sort

                    Expect.equal (search [ "one" ]) [ "a.txt"; "kept.log"; "new/å d.txt" ] "each of them once"
                    Expect.isEmpty (search [ "o.e" ]) "nothing found"
                finally
                    deleteTree outside

            testCase "a blob reader gives what showFile gives, with one process"
            <| fun () ->
                use fx = FixtureRepo.Create()
                let big = String('x', 200_000)

                let files =
                    [
                        "plain.txt", "1\n2\n"
                        "empty.txt", ""
                        "no newline.txt", "end"
                        "crlf.txt", "1\r\n2\r\n"
                        "bom.txt", "\uFEFFtext\n"
                        "dir/å b.txt", "å€😀\n"
                        "header.txt", "0123456789012345678901234567890123456789 blob 3\nabc\n"
                        "zero.bin", "a\000b"
                        "big.txt", big
                    ]

                for path, text in files do
                    fx.Write(path, text)

                File.WriteAllBytes(Path.Combine(fx.Root, "invalid.bin"), [| 0xFFuy; 0x0Auy; 0xC3uy |])
                let sha = fx.Commit "base"
                let repo = fx.Open()
                use blobs = new Git.BlobReader(repo)

                let paths = "invalid.bin" :: List.map fst files

                // More at once than there are processes, and each has to get its own text.
                let read =
                    [ for _ in 1..3 -> paths ]
                    |> List.concat
                    |> List.map (fun path ->
                        async {
                            let! text = blobs.Read(sha, rp path, 1_000_000)
                            return path, text
                        })
                    |> Async.Parallel
                    |> sync

                Expect.equal blobs.Started 1 "one process"

                for path, text in read do
                    let shown = Git.showFile repo sha (rp path) |> sync |> ok "show"
                    Expect.equal (ok "read" text) (Git.Text shown) path

            testCase "a blob reader leaves out a large file and still reads the next one"
            <| fun () ->
                use fx = FixtureRepo.Create()
                fx.Write("exact.txt", String('x', 1000))
                fx.Write("bom.txt", "\uFEFF" + String('x', 1000))
                fx.Write("over.txt", String('x', 1001))
                fx.Write("large.txt", String('x', 3_000_000))
                let sha = fx.Commit "base"
                use blobs = new Git.BlobReader(fx.Open())

                let read path =
                    blobs.Read(sha, rp path, 1000) |> sync |> ok path

                Expect.equal (read "large.txt") Git.TooLarge "large"
                Expect.equal (read "exact.txt") (Git.Text(String('x', 1000))) "at the limit"
                Expect.equal (read "over.txt") Git.TooLarge "one byte over"
                Expect.equal (read "bom.txt") (Git.Text(String('x', 1000))) "the mark does not count"

            testCase "a blob reader fails as showFile does, and still reads the next file"
            <| fun () ->
                use fx = FixtureRepo.Create()
                fx.Write("dir/a.txt", "a\n")
                let gitlink = "100000000000000000000000000000000000000a"

                fx.Git [ "update-index"; "--add"; "--cacheinfo"; $"160000,{gitlink},sub" ]
                |> ignore

                let sha = fx.Commit "base"
                let repo = fx.Open()
                use blobs = new Git.BlobReader(repo)

                for path in [ "missing.txt"; "dir"; "sub" ] do
                    match blobs.Read(sha, rp path, 1000) |> sync, Git.showFile repo sha (rp path) |> sync with
                    | Error read, Error shown -> Expect.equal read shown path
                    | other -> failtestf "%s: expected two errors, got %A" path other

                Expect.equal (blobs.Read(sha, rp "dir/a.txt", 1000) |> sync |> ok "next") (Git.Text "a\n") "next"
                Expect.equal blobs.Started 1 "the same process"

                match blobs.Read("HEAD", rp "dir/a.txt", 1000) |> sync with
                | Error(Git.InvalidRef "HEAD") -> ()
                | other -> failtestf "expected InvalidRef, got %A" other

            testCase "a blob reader cannot be given a second request, or another file, by a file name"
            <| fun () ->
                use fx = FixtureRepo.Create()
                fx.Write("a.txt", "right\n")
                fx.Write("b.txt", "wrong\n")
                let first = fx.Commit "base"
                let blob = (fx.Git [ "rev-parse"; first + ":b.txt" ]).Trim()
                let names = [ "a.txt\r"; $"a.txt\n{first}:a.txt" ]

                for name in names do
                    fx.Git
                        [
                            "-c"
                            "core.protectNTFS=false"
                            "update-index"
                            "--add"
                            "--cacheinfo"
                            $"100644,{blob},{name}"
                        ]
                    |> ignore

                fx.Git [ "commit"; "-q"; "-m"; "names" ] |> ignore
                let repo = fx.Open()
                let sha = Git.resolveCommit repo "HEAD" |> sync |> ok "HEAD"
                use blobs = new Git.BlobReader(repo)

                for name in names do
                    let path =
                        match Paths.ofGitPath name with
                        | Ok path -> path
                        | Error e -> failtestf "%A" e

                    Expect.equal (blobs.Read(sha, path, 1000) |> sync |> ok "read") (Git.Text "wrong\n") "its own text"
                    Expect.equal (blobs.Read(sha, rp "a.txt", 1000) |> sync |> ok "a") (Git.Text "right\n") "the next"

            testCase "a blob reader still reads when its process has ended, and after it is disposed"
            <| fun () ->
                use fx = FixtureRepo.Create()
                fx.Write("a.txt", "a\n")
                let sha = fx.Commit "base"
                let blobs = new Git.BlobReader(fx.Open())

                let read () =
                    blobs.Read(sha, rp "a.txt", 1000) |> sync |> ok "read"

                Expect.equal (read ()) (Git.Text "a\n") "before"
                blobs.StopProcess()
                Expect.equal (read ()) (Git.Text "a\n") "after its process was stopped"
                (blobs :> IDisposable).Dispose()
                let started = blobs.Started
                Expect.equal (read ()) (Git.Text "a\n") "after it is disposed"
                Expect.equal blobs.Started started "no new process that nothing would stop"

            testCase "a blob reader whose git does not answer in time reads with showFile, and starts no other"
            <| fun () ->
                use fx = FixtureRepo.Create()
                fx.Write("a.txt", "a\n")
                let sha = fx.Commit "base"
                let hang = [ "-c"; "alias.hang=!sleep 30"; "hang" ]
                use blobs = new Git.BlobReader(fx.Open(), TimeSpan.FromSeconds 1.0, hang)

                let read () =
                    blobs.Read(sha, rp "a.txt", 1000) |> sync |> ok "read"

                Expect.equal (read ()) (Git.Text "a\n") "read anyway"
                Expect.isTrue (hasEnded blobs.LastProcessId) "stopped"
                Expect.equal (read ()) (Git.Text "a\n") "again"
                Expect.equal blobs.Started 1 "no other process"

            testCase "a blob reader whose git answers something else reads with showFile, and starts no other"
            <| fun () ->
                use fx = FixtureRepo.Create()
                fx.Write("a.txt", "a\n")
                let sha = fx.Commit "base"

                let other =
                    [
                        "-c"
                        "alias.other=!echo 0123456789012345678901234567890123456789 blob x; cat"
                        "other"
                    ]

                use blobs = new Git.BlobReader(fx.Open(), TimeSpan.FromSeconds 60.0, other)

                let read () =
                    blobs.Read(sha, rp "a.txt", 1000) |> sync |> ok "read"

                Expect.equal (read ()) (Git.Text "a\n") "read anyway"
                Expect.equal (read ()) (Git.Text "a\n") "again"
                Expect.equal blobs.Started 1 "no other process"

            testCase
                "a blob reader stops its git at once when the run is cancelled, and starts none for a cancelled run"
            <| fun () ->
                use fx = FixtureRepo.Create()
                fx.Write("a.txt", "a\n")
                let sha = fx.Commit "base"
                let hang = [ "-c"; "alias.hang=!sleep 30"; "hang" ]
                let blobs = new Git.BlobReader(fx.Open(), TimeSpan.FromSeconds 60.0, hang)
                use cancel = new Threading.CancellationTokenSource(TimeSpan.FromSeconds 1.0)
                let watch = Diagnostics.Stopwatch.StartNew()

                let reading =
                    Async.StartAsTask(blobs.Read(sha, rp "a.txt", 1000), cancellationToken = cancel.Token)

                Expect.throws (fun () -> reading.Wait()) "cancelled"
                Expect.isTrue (hasEnded blobs.LastProcessId) "stopped"
                (blobs :> IDisposable).Dispose()
                Expect.isLessThan watch.Elapsed.TotalSeconds 20.0 "at once"
                Expect.equal blobs.Started 1 "one process"

                use cancelled = new Threading.CancellationTokenSource()
                cancelled.Cancel()
                use fresh = new Git.BlobReader(fx.Open())

                Expect.throws
                    (fun () ->
                        Async.RunSynchronously(fresh.Read(sha, rp "a.txt", 1000), cancellationToken = cancelled.Token)
                        |> ignore)
                    "cancelled"

                Expect.equal fresh.Started 0 "no process"
        ]
