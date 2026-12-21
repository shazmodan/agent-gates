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

let private copy (repo: FixtureRepo) keep work =
    Workspace.withCopy (repo.Open()) keep work

[<Tests>]
let tests =
    testList
        "Workspace"
        [
            testCase "has what git knows or would add, and is removed"
            <| fun () ->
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
                    copy repo false (fun directory ->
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
                File.SetAttributes(repo.FullPath "å ö.txt", FileAttributes.Normal)

            testCase "is kept when asked, and removed after an exception or when cancelled"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom [ "a.txt", "a" ]

                let kept =
                    copy repo true (fun directory -> async.Return(Ok directory))
                    |> Async.RunSynchronously

                let kept = Expect.wantOk kept "a copy"
                Expect.equal (contents kept) [ "a.txt", "a" ] "kept"
                deleteTreeWithRetry kept

                let mutable seen = ""

                let failing =
                    copy repo false (fun directory ->
                        async {
                            seen <- directory
                            return failwith<Result<unit, string>> "broken"
                        })

                Expect.throws (fun () -> Async.RunSynchronously failing |> ignore) "not hidden"
                Expect.isFalse (seen = "" || Directory.Exists seen) "removed after an exception"

                use cancellation = new CancellationTokenSource()

                let waiting =
                    copy repo false (fun directory ->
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

                Expect.isFalse (Directory.Exists seen) "removed when cancelled"

            testCase "links are followed only to files of the repository"
            <| fun () ->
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
                            copy repo false (fun directory -> async.Return(Ok(contents directory)))
                            |> Async.RunSynchronously

                        Expect.equal files (Ok [ "a.txt", "a"; "inside.txt", "a" ]) "nothing else"
                    finally
                        deleteTreeWithRetry outside
        ]
