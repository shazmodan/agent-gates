module AgentGates.ChangeGuard.Tests.CollectTests

open System
open System.IO
open System.Text
open Expecto
open AgentGates.Core.Findings
open AgentGates.ChangeGuard
open AgentGates.ChangeGuard.Tests.RuleMatrix
open AgentGates.TestSupport.FixtureRepo

let private pragma = "#pragma warning disable CS8602\n"

let private withRepo (test: FixtureRepo -> unit) =
    use repo = FixtureRepo.Create()
    repo.Write("src/A.cs", "class A { }\n")
    repo.Commit "base" |> ignore
    test repo

let private summary (findings: Finding list) =
    findings
    |> List.map (fun f -> f.RuleId, f.Location |> Option.map (fun l -> l.Path, l.StartLine))

let private expectSkipped (findings: Finding list) =
    let f = List.exactlyOne findings
    Expect.equal (f.RuleId, f.Severity) ("CG000", Severity.Error) "an error, nothing else"
    f

[<Tests>]
let tests =
    testList
        "Collect"
        [
            testCase "untracked files are analyzed, ignored files are not"
            <| fun () ->
                withRepo (fun repo ->
                    repo.Write(".gitignore", "ignored/\n")
                    repo.Write("ignored/X.cs", pragma)
                    repo.Write("src/New file å.cs", pragma)

                    Expect.equal
                        (summary (analyze repo None))
                        [ "CG001", Some("src/New file å.cs", 1) ]
                        "untracked only")

            testCase "staged, unstaged and committed changes since the merge-base are analyzed"
            <| fun () ->
                withRepo (fun repo ->
                    repo.Git [ "switch"; "-q"; "-c"; "work" ] |> ignore
                    repo.Write("src/Committed.cs", pragma)
                    repo.Commit "work" |> ignore
                    repo.Write("src/Staged.cs", "#pragma warning disable CS1\n")
                    repo.Git [ "add"; "-A" ] |> ignore
                    repo.Write("src/A.cs", "#nullable disable\nclass A { }\n")

                    Expect.equal
                        (summary (analyze repo None) |> List.choose snd |> List.sort)
                        [ "src/A.cs", 1; "src/Committed.cs", 1; "src/Staged.cs", 1 ]
                        "all three")

            testCase "changes made on main after the merge-base are not attributed to the branch"
            <| fun () ->
                withRepo (fun repo ->
                    repo.Git [ "switch"; "-q"; "-c"; "work" ] |> ignore
                    repo.Git [ "switch"; "-q"; "main" ] |> ignore
                    repo.Write("src/Main.cs", pragma)
                    repo.Commit "on main" |> ignore
                    repo.Git [ "switch"; "-q"; "work" ] |> ignore
                    Expect.isEmpty (analyze repo None) "no findings")

            testCase "--head analyzes the commit and ignores the working tree"
            <| fun () ->
                withRepo (fun repo ->
                    repo.Git [ "switch"; "-q"; "-c"; "work" ] |> ignore
                    repo.Write("src/B.cs", pragma)
                    let sha = repo.Commit "work"
                    repo.Write("src/B.cs", "class B { }\n")
                    repo.Write("src/C.cs", "#nullable disable\n")

                    Expect.equal (summary (analyze repo (Some sha))) [ "CG001", Some("src/B.cs", 1) ] "the commit only")

            testCase "a renamed file is compared with its old version"
            <| fun () ->
                withRepo (fun repo ->
                    let body = String.replicate 30 "// text\n"
                    repo.Write("src/Old.cs", pragma + body)
                    repo.Commit "old" |> ignore
                    repo.Git [ "mv"; "src/Old.cs"; "src/New.cs" ] |> ignore
                    repo.Write("src/New.cs", pragma + body + "#nullable disable\n")

                    Expect.equal (summary (analyze repo None)) [ "CG015", Some("src/New.cs", 32) ] "only the new line")

            testCase "renaming a file that was not C# counts all of it as added"
            <| fun () ->
                withRepo (fun repo ->
                    repo.Write("src/Old.txt", pragma + String.replicate 30 "// text\n")
                    repo.Commit "old" |> ignore
                    repo.Git [ "mv"; "src/Old.txt"; "src/New.cs" ] |> ignore
                    Expect.equal (summary (analyze repo None)) [ "CG001", Some("src/New.cs", 1) ] "now compiled")

            testCase "marking sources as binary in .gitattributes does not hide changes"
            <| fun () ->
                withRepo (fun repo ->
                    repo.Write(".gitattributes", "*.cs binary\n")
                    repo.Write("src/A.cs", pragma + "class A { }\n")
                    Expect.equal (summary (analyze repo None)) [ "CG001", Some("src/A.cs", 1) ] "still found")

            testCase "CRLF files give the same positions"
            <| fun () ->
                withRepo (fun repo ->
                    repo.Write("src/A.cs", "class A { }\r\n\r\n#pragma warning disable CS1\r\n")
                    Expect.equal (summary (analyze repo None)) [ "CG001", Some("src/A.cs", 3) ] "line 3")

            testCase "a file over 2 MB is an error, not a pass"
            <| fun () ->
                withRepo (fun repo ->
                    repo.Write("src/Big.cs", pragma + String('/', Collect.maxFileSize))
                    let f = expectSkipped (analyze repo None)
                    Expect.stringContains f.Message "2 MB" "says why")

            testCase "a file that is not UTF-8 text is an error, not a pass"
            <| fun () ->
                withRepo (fun repo ->
                    File.WriteAllText(repo.FullPath "src/Wide.cs", pragma, Encoding.Unicode)
                    expectSkipped (analyze repo None) |> ignore)

            testCase "changing a file that could not be scanned before either is an error"
            <| fun () ->
                withRepo (fun repo ->
                    let big = String('/', Collect.maxFileSize + 1)
                    repo.Write("src/Big.cs", big)
                    repo.Commit "big" |> ignore
                    repo.Write("src/Big.cs", big + "\n// more\n")
                    let f = analyze repo None |> List.exactlyOne
                    Expect.equal (f.RuleId, f.Severity) ("CG000", Severity.Error) "error")

            testCase "making an unscannable file scannable is a note"
            <| fun () ->
                withRepo (fun repo ->
                    repo.Write("src/Big.cs", String('/', Collect.maxFileSize + 1))
                    repo.Commit "big" |> ignore
                    repo.Write("src/Big.cs", "class Big { }\n")
                    let f = analyze repo None |> List.exactlyOne
                    Expect.equal (f.RuleId, f.Severity) ("CG000", Severity.Note) "note")

            testCase "after a few parser timeouts the remaining files are not scanned"
            <| fun () ->
                withRepo (fun repo ->
                    let fileCount = 60

                    for i in 1..fileCount do
                        repo.Write($"src/T{i}.cs", "class T { }\n")

                    let mutable calls = 0

                    let slowScanner: Model.Scanner =
                        fun _ _ ->
                            Threading.Interlocked.Increment &calls |> ignore

                            { Model.emptyScan with
                                Skipped = Some "slow"
                                TimedOut = true
                            }

                    let result =
                        Collect.run Settings.defaults (fun _ _ -> Some slowScanner) (repo.Open()) "main" None
                        |> Async.RunSynchronously

                    match result with
                    | Error e -> failtest (Collect.describe e)
                    | Ok changes ->
                        Expect.isLessThanOrEqual calls (Collect.maxTimeouts + 8) "only scans already running continue"
                        // So many files are also CG051.
                        let findings = Rules.evaluate changes |> List.filter (fun f -> f.RuleId = "CG000")

                        Expect.hasLength findings fileCount "every file is reported"
                        Expect.all findings (fun f -> f.Severity = Severity.Error) "as errors")

            testCase "a symbolic link is not followed"
            <| fun () ->
                withRepo (fun repo ->
                    let outside = tempDirectory "agent-gates-outside"

                    try
                        let target = Path.Combine(outside, "Secret.cs")
                        File.WriteAllText(target, pragma)

                        let created =
                            try
                                File.CreateSymbolicLink(repo.FullPath "src/Link.cs", target) |> ignore
                                true
                            with
                            | :? IOException
                            | :? UnauthorizedAccessException when OperatingSystem.IsWindows() ->
                                // Creating links needs a privilege on Windows; Linux CI covers this.
                                false

                        if created then
                            expectSkipped (analyze repo None) |> ignore
                    finally
                        deleteTree outside)

            testCase "a nested repository is not part of the change"
            <| fun () ->
                withRepo (fun repo ->
                    repo.Write("nested/X.cs", pragma)
                    repo.Git [ "init"; "-q"; "nested" ] |> ignore
                    repo.Git [ "-C"; "nested"; "add"; "-A" ] |> ignore

                    repo.Git
                        [
                            "-C"
                            "nested"
                            "-c"
                            "user.name=F"
                            "-c"
                            "user.email=f@example.invalid"
                            "commit"
                            "-q"
                            "-m"
                            "x"
                        ]
                    |> ignore

                    repo.Write("src/B.cs", pragma)
                    Expect.equal (summary (analyze repo None)) [ "CG001", Some("src/B.cs", 1) ] "outer file only")

            testCase "an unknown base ref is an error"
            <| fun () ->
                withRepo (fun repo ->
                    let result =
                        Collect.run Settings.defaults Rules.scannerFor (repo.Open()) "no-such-ref" None
                        |> Async.RunSynchronously

                    Expect.isError result "error")
        ]
