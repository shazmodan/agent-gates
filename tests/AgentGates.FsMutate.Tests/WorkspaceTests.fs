/// The temporary copy of the repository.
module AgentGates.FsMutate.Tests.WorkspaceTests

open System
open System.IO
open System.Threading
open Expecto
open AgentGates.FsMutate
open AgentGates.TestSupport.FixtureRepo

/// All files below a directory with their texts, except those of git.
let private contents (directory: string) =
    [
        for file in Directory.GetFiles(directory, "*", SearchOption.AllDirectories) do
            let path = Path.GetRelativePath(directory, file).Replace('\\', '/')

            if not (path.StartsWith ".git/") then
                path, File.ReadAllText file
    ]
    |> List.sort

/// Calls `work` with a directory for the copies, and with what was reported.
let private withParent (work: string -> ResizeArray<string> -> unit) =
    let parent = tempDirectory "fsmutate-copies"

    try
        work parent (ResizeArray())
    finally
        deleteTreeWithRetry parent

let private copy parent (warnings: ResizeArray<string>) (repo: FixtureRepo) keep work =
    Workspace.withCopy parent warnings.Add keep (repo.Open()) work

[<Tests>]
let tests =
    testList
        "Workspace"
        [
            testCase "has what git knows or would add, and is removed"
            <| fun () ->
                withParent (fun parent warnings ->
                    use repo =
                        FixtureRepo.CreateFrom
                            [
                                "src/A.fs", "a"
                                "gone.txt", "x"
                                "å ö.txt", "b"
                                ".gitignore", "*.secret\nbin/\n"
                            ]

                    repo.Write("src/A.fs", "changed")
                    repo.Write("new/C.fs", "c")
                    repo.Write("my.secret", "s")
                    repo.Write("bin/A.dll", "d")
                    repo.Delete "gone.txt"
                    File.SetAttributes(repo.FullPath "å ö.txt", FileAttributes.ReadOnly)
                    let before = contents repo.Root

                    let directory, files =
                        copy parent warnings repo false (fun directory ->
                            async {
                                let files = contents directory

                                for file, _ in files do
                                    File.WriteAllText(Path.Combine(directory, file), "mutated")

                                return Ok(directory, files)
                            })
                        |> Async.RunSynchronously
                        |> fun result -> Expect.wantOk result "a copy"

                    Expect.equal
                        files
                        (List.sort
                            [
                                "src/A.fs", "changed"
                                "å ö.txt", "b"
                                ".gitignore", "*.secret\nbin/\n"
                                "new/C.fs", "c"
                            ])
                        "files"

                    Expect.isFalse (Directory.Exists directory) "removed"
                    Expect.equal (contents repo.Root) before "the repository is as it was"
                    File.SetAttributes(repo.FullPath "å ö.txt", FileAttributes.Normal))

            testCase "is kept when asked, and removed after an exception or when cancelled"
            <| fun () ->
                withParent (fun parent warnings ->
                    use repo = FixtureRepo.CreateFrom [ "a.txt", "a" ]

                    let kept =
                        copy parent warnings repo true (fun directory -> async.Return(Ok directory))
                        |> Async.RunSynchronously

                    let kept = Expect.wantOk kept "a copy"
                    Expect.equal (contents kept) [ "a.txt", "a" ] "kept"
                    Expect.equal (List.ofSeq warnings) [ $"the copy is {kept}" ] "and said"

                    let mutable seen = ""

                    let failing =
                        copy parent warnings repo false (fun directory ->
                            async {
                                seen <- directory
                                return failwith<Result<unit, string>> "broken"
                            })

                    Expect.throws (fun () -> Async.RunSynchronously failing |> ignore) "not hidden"
                    Expect.isFalse (seen = "" || Directory.Exists seen) "removed after an exception"

                    use cancellation = new CancellationTokenSource()

                    let waiting =
                        copy parent warnings repo false (fun directory ->
                            async {
                                seen <- directory
                                cancellation.Cancel()
                                do! Async.Sleep 60_000
                                return Ok()
                            })

                    Expect.throwsT<OperationCanceledException>
                        (fun () ->
                            Async.RunSynchronously(waiting, cancellationToken = cancellation.Token)
                            |> ignore)
                        "cancelled"

                    Expect.isFalse (Directory.Exists seen) "removed when cancelled")

            testCase "copies of runs that were killed are removed by the next one, but none that is used or kept"
            <| fun () ->
                withParent (fun parent warnings ->
                    use repo = FixtureRepo.CreateFrom [ "a.txt", "a"; "empty.txt", "" ]
                    let copies = Path.Combine(parent, "mutants")
                    let killed = Path.Combine(copies, "run-killed")
                    let kept = Path.Combine(copies, "kept-1")

                    for directory in [ killed; kept ] do
                        Directory.CreateDirectory directory |> ignore
                        File.WriteAllText(Path.Combine(directory, "x"), "x")

                    File.WriteAllText(killed + ".lock", "")
                    File.WriteAllText(Path.Combine(copies, "run-gone.lock"), "")

                    // As files of a build can be.
                    File.SetAttributes(Path.Combine(killed, "x"), FileAttributes.ReadOnly)

                    let nested =
                        copy parent warnings repo false (fun first ->
                            async {
                                let! second = copy parent warnings repo false (fun _ -> async.Return(Ok()))
                                Expect.isOk second "another run"
                                return Ok(contents first)
                            })
                        |> Async.RunSynchronously

                    Expect.equal nested (Ok [ "a.txt", "a"; "empty.txt", "" ]) "still there"
                    Expect.equal (Directory.GetFileSystemEntries copies) [| kept |] "nothing else, also no locks"
                    Expect.equal (List.ofSeq warnings) [] "nothing to say")

            testCase "a link with the name of a copy is left alone, with what it leads to"
            <| fun () ->
                withParent (fun parent warnings ->
                    use repo = FixtureRepo.CreateFrom [ "a.txt", "a" ]
                    let outside = tempDirectory "fsmutate-outside"
                    let link = Path.Combine(parent, "mutants", "run-link")

                    try
                        Directory.CreateDirectory(Path.GetDirectoryName link) |> ignore
                        File.WriteAllText(Path.Combine(outside, "x"), "x")
                        createDirectoryLink link outside

                        Expect.isOk
                            (copy parent warnings repo false (fun _ -> async.Return(Ok()))
                             |> Async.RunSynchronously)
                            "a run"

                        Expect.isTrue (Directory.Exists link) "the link"
                        Expect.equal (contents outside) [ "x", "x" ] "the files"
                    finally
                        deleteLink link
                        deleteTreeWithRetry outside)

            testCase "a directory that leads somewhere else is not copied"
            <| fun () ->
                withParent (fun parent warnings ->
                    use repo =
                        FixtureRepo.CreateFrom [ "a.txt", "a"; "outside/secret.txt", "x"; "inside/config", "x" ]

                    let outside = tempDirectory "fsmutate-outside"

                    try
                        File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret")

                        for link, target in [ "outside", outside; "inside", repo.FullPath ".git" ] do
                            Directory.Delete(repo.FullPath link, true)
                            createDirectoryLink (repo.FullPath link) target

                        let files =
                            copy parent warnings repo false (fun directory -> async.Return(Ok(contents directory)))
                            |> Async.RunSynchronously

                        for link in [ "outside"; "inside" ] do
                            deleteLink (repo.FullPath link)

                        Expect.equal files (Ok [ "a.txt", "a" ]) "only the file that is really there"
                    finally
                        deleteTreeWithRetry outside)

            testCase "links are followed only to files of the repository"
            <| fun () ->
                withParent (fun parent warnings ->
                    // Windows needs a right for them that not everybody has.
                    if not (OperatingSystem.IsWindows()) then
                        let outside = tempDirectory "fsmutate-outside"

                        try
                            File.WriteAllText(Path.Combine(outside, "secret.txt"), "secret")
                            use repo = FixtureRepo.CreateFrom [ "a.txt", "a" ]

                            for name, target in
                                [
                                    "inside.txt", "a.txt"
                                    "outside.txt", Path.Combine(outside, "secret.txt")
                                    "config.txt", ".git/config"
                                    "missing.txt", "nowhere"
                                ] do
                                File.CreateSymbolicLink(repo.FullPath name, target) |> ignore

                            Directory.CreateSymbolicLink(repo.FullPath "directory", outside) |> ignore

                            let files =
                                copy parent warnings repo false (fun directory -> async.Return(Ok(contents directory)))
                                |> Async.RunSynchronously

                            Expect.equal files (Ok [ "a.txt", "a"; "inside.txt", "a" ]) "nothing else"
                        finally
                            deleteTreeWithRetry outside)
        ]
