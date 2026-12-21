/// Listing the mutants of the fixture. Its README has the same ones.
module AgentGates.FsMutate.IntegrationTests.DryRunTests

open System
open System.IO
open System.Threading
open Expecto
open AgentGates.FsMutate
open AgentGates.FsMutate.IntegrationTests.Fixture
open AgentGates.TestSupport.FixtureRepo

let private run (repo: FixtureRepo) (args: string list) =
    use out = new StringWriter()
    use err = new StringWriter()

    let copies = tempDirectory "fsmutate-copies"

    try
        let args = [ "--project"; "Calc/Calc.fsproj"; "--dry-run" ] @ args

        let code =
            Cli.runIn { Directory = Ok copies } repo.Root CancellationToken.None out err (Array.ofList args)

        let lines =
            out.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)
            |> List.ofArray

        code, lines, err.ToString()
    finally
        deleteTreeWithRetry copies

[<Tests>]
let tests =
    testSequenced
    <| testList
        "Dry run"
        [
            testCase "lists the mutants of the fixture and leaves the repository alone"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files
                let code, lines, err = run repo []
                Expect.equal (code, err) (0, "") "it worked"

                Expect.equal
                    lines
                    [
                        "Calc/Rules.fs:4:26 compare: age >= 18 → age > 18"
                        "Calc/Rules.fs:8:8 compare: total >= 100 → total > 100"
                        "Calc/Rules.fs:8:26 arith: total - 10 → total + 10"
                        "Calc/Rules.fs:10:38 compare: b = 0 → b <> 0"
                        "Calc/Rules.fs:10:59 option: Some(a / b) → None"
                        "Calc/Rules.fs:10:64 arith: a / b → a * b"
                        "Calc/Rules.fs:20:14 compare: n < 0 → n <= 0"
                        "Calc/Rules.fs:20:14 guard: n < 0 → true"
                        "Calc/Rules.fs:20:23 string: \"negative\" → \"\""
                        "Calc/Rules.fs:21:12 string: \"zero\" → \"\""
                        "Calc/Rules.fs:22:12 string: \"positive\" → \"\""
                        "Calc/Rules.fs:25:48 filter: List.filter (fun n -> n > 0) → List.filter (((fun n -> n > 0)) >> not)"
                        "Calc/Rules.fs:25:70 compare: n > 0 → n >= 0"
                        "Calc/Rules.fs:28:28 arith: \"Hello \" + name → \"Hello \" - name"
                        "Calc/Rules.fs:28:28 string: \"Hello \" → \"\""
                        "Calc/Rules.fs:31:51 logic: isAdmin && not isBlocked → isAdmin || not isBlocked"
                        "Calc/Rules.fs:31:62 not: not isBlocked → isBlocked"
                        "Calc/Rules.fs:33:38 isEmpty: List.isEmpty names → not (List.isEmpty names)"
                        "Calc/Rules.fs:36:23 arith: n * 2 → n / 2"
                        "Calc/Loops.fs:7:11 compare: List.length seen < limit → List.length seen <= limit"
                        "20 mutants, 0 ignored"
                    ]
                    "mutants"

                Expect.equal (repo.Git [ "status"; "--porcelain"; "--ignored" ]) "" "nothing new, also nothing ignored"
                Expect.equal (repo.Git [ "diff"; "HEAD" ]) "" "nothing changed"

            testCase "with a choice of mutators and files"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files

                let _, lines, _ =
                    run repo [ "--mutators"; "result,compare"; "--exclude"; "**/Rules.fs" ]

                Expect.equal (List.last lines) "1 mutants, 0 ignored" "only the loop"
                let _, lines, _ = run repo [ "--mutators"; "result" ]
                Expect.equal lines.Length 3 "two sides, and the line with the number"

            testCase "only lines that changed since a commit, with what is not committed"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files
                let rules = repo.FullPath "Calc/Rules.fs"

                let replace (before: string) (after: string) =
                    File.WriteAllText(rules, File.ReadAllText(rules).Replace(before, after))

                let since = [ "--since"; "main" ]
                repo.Git [ "switch"; "-q"; "-c"; "feature" ] |> ignore
                let code, lines, err = run repo since
                Expect.equal (code, lines, err) (0, [ "0 mutants, 0 ignored" ], "") "nothing changed"
                replace "age >= 18" "age >= 21"
                repo.Git [ "commit"; "-qam"; "age" ] |> ignore
                // What the base gets later is not a change of this branch.
                repo.Git [ "branch"; "-f"; "later"; "main" ] |> ignore

                Expect.equal
                    (run repo since)
                    (0, [ "Calc/Rules.fs:4:26 compare: age >= 21 → age > 21"; "1 mutants, 0 ignored" ], "")
                    "only the function that changed"

                replace "n * 2" "n * 3"
                repo.Write("Calc/New.fs", "module Calc.New\n\nlet isNew = true\n")
                let project = Map.find "Calc/Calc.fsproj" (Map.ofList files)

                repo.Write(
                    "Calc/Calc.fsproj",
                    project.Replace("<Compile Include=\"Loops.fs\" />", "<Compile Include=\"New.fs\" />")
                )

                let _, lines, _ = run repo since

                Expect.equal
                    lines
                    [
                        "Calc/Rules.fs:4:26 compare: age >= 21 → age > 21"
                        "Calc/Rules.fs:36:23 arith: n * 3 → n / 3"
                        "Calc/New.fs:3:13 bool: true → false"
                        "3 mutants, 0 ignored"
                    ]
                    "with what is not committed, also a new file"

                let code, _, err = run repo [ "--since"; "nothing" ]
                Expect.equal code 2 "no such branch"
                Expect.stringContains err "nothing" "which"

            testCase "renamed, staged and Windows files since a commit"
            <| fun () ->
                let crlf = "module Calc.Crlf\r\n\r\nlet a = 1 > 2\r\nlet b = 3 > 4\r\n"
                let project = Map.find "Calc/Calc.fsproj" (Map.ofList files)

                let withFiles (names: string list) =
                    let items =
                        names
                        |> List.map (fun name -> $"<Compile Include=\"{name}\" />")
                        |> String.concat ""

                    project
                        .Replace("<Compile Include=\"Rules.fs\" />", items)
                        .Replace("<Compile Include=\"Loops.fs\" />", "")

                use repo =
                    FixtureRepo.CreateFrom(
                        ("Calc/Crlf.fs", crlf)
                        :: ("Calc/Calc.fsproj", withFiles [ "Rules.fs"; "Crlf.fs" ])
                        :: (files |> List.filter (fun (path, _) -> path <> "Calc/Calc.fsproj"))
                    )

                repo.Git [ "mv"; "Calc/Rules.fs"; "Calc/Moved.fs" ] |> ignore
                File.WriteAllText(repo.FullPath "Calc/Crlf.fs", crlf.Replace("3 > 4", "3 > 5"))
                repo.Write("Calc/Staged.fs", "module Calc.Staged\n\nlet isNew = true\n")
                repo.Git [ "add"; "Calc/Staged.fs" ] |> ignore
                repo.Write("Calc/Calc.fsproj", withFiles [ "Moved.fs"; "Crlf.fs"; "Staged.fs" ])
                let since = [ "--since"; "HEAD" ]

                Expect.equal
                    (run repo since)
                    (0,
                     [
                         "Calc/Crlf.fs:4:9 compare: 3 > 5 → 3 >= 5"
                         "Calc/Staged.fs:3:13 bool: true → false"
                         "2 mutants, 0 ignored"
                     ],
                     "")
                    "nothing of the file that only moved"

                let moved = repo.FullPath "Calc/Moved.fs"
                File.WriteAllText(moved, File.ReadAllText(moved).Replace("n * 2", "n * 3"))
                let _, lines, _ = run repo since
                Expect.equal lines.Head "Calc/Moved.fs:36:23 arith: n * 3 → n / 3" "the line that changed too"
                Expect.equal lines.Length 4 "and no other"

            testCase "a report in a file, and without mutants no build and no failure"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files
                let copies = tempDirectory "fsmutate-copies"
                let output = Path.Combine(copies, "report.sarif")

                try
                    use out = new StringWriter()
                    use err = new StringWriter()

                    let code =
                        Cli.runIn
                            {
                                Directory = Ok(Path.Combine(copies, "copies"))
                            }
                            repo.Root
                            CancellationToken.None
                            out
                            err
                            [|
                                "--project"
                                "Calc/Calc.fsproj"
                                "--tests"
                                // It could not be built.
                                "Calc/Calc.fsproj"
                                "--since"
                                "HEAD"
                                "--threshold"
                                "100"
                                "--format"
                                "sarif"
                                "--output"
                                output
                            |]

                    Expect.equal (code, out.ToString()) (0, "") "it worked"
                    Expect.equal (err.ToString()) "mutation score n/a: no mutants to test\n" "the summary"
                    Expect.stringContains (File.ReadAllText output) "FSM001" "the report"
                finally
                    deleteTreeWithRetry copies

            testCase "a project that cannot be read is an error of the tool"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files
                repo.Write("Calc/Calc.fsproj", "<Project Sdk=\"Microsoft.NET.Sdk\">")
                let code, lines, err = run repo []
                Expect.equal (code, lines) (2, []) "no result"
                Expect.stringContains err "fsmutate: cannot read Calc.fsproj: " "why"
        ]
