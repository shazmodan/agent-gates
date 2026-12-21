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
                        "20 mutants, 0 of them ignored"
                    ]
                    "mutants"

                Expect.equal (repo.Git [ "status"; "--porcelain"; "--ignored" ]) "" "nothing new, also nothing ignored"
                Expect.equal (repo.Git [ "diff"; "HEAD" ]) "" "nothing changed"

            testCase "with a choice of mutators and files"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files

                let _, lines, _ =
                    run repo [ "--mutators"; "result,compare"; "--exclude"; "**/Rules.fs" ]

                Expect.equal (List.last lines) "1 mutants, 0 of them ignored" "only the loop"
                let _, lines, _ = run repo [ "--mutators"; "result" ]
                Expect.equal lines.Length 3 "two sides, and the line with the number"

            testCase "a project that cannot be read is an error of the tool"
            <| fun () ->
                use repo = FixtureRepo.CreateFrom files
                repo.Write("Calc/Calc.fsproj", "<Project Sdk=\"Microsoft.NET.Sdk\">")
                let code, lines, err = run repo []
                Expect.equal (code, lines) (2, []) "no result"
                Expect.stringContains err "fsmutate: cannot read Calc.fsproj: " "why"
        ]
