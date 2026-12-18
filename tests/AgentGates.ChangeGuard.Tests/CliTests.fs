module AgentGates.ChangeGuard.Tests.CliTests

open System.IO
open System.Text.Json
open Expecto
open AgentGates.ChangeGuard
open AgentGates.TestSupport.FixtureRepo

let private runCli (args: string list) =
    use out = new StringWriter()
    use err = new StringWriter()
    let code = Cli.run out err (Array.ofList args)
    code, out.ToString(), err.ToString()

/// Runs the CLI on a repository whose working tree adds `line` to a C# file.
let private runWith (line: string) (args: string list) =
    use repo = FixtureRepo.Create()
    repo.Write("src/A.cs", "class A { }\n")
    repo.Commit "base" |> ignore
    repo.Write("src/A.cs", "class A { }\n" + line + "\n")
    runCli ([ "--repo"; repo.Root ] @ args)

let private error = "#pragma warning disable CS8602"
let private warning = "#nullable disable"

[<Tests>]
let tests =
    testList
        "Cli end to end"
        [
            testCase "an error finding exits with 1"
            <| fun () ->
                let code, out, _ = runWith error []
                Expect.equal code 1 "exit code"
                Expect.stringContains out "CG001 src/A.cs:2:1" "finding"
                Expect.stringContains out "1 error, 0 warnings, 0 notes" "summary"

            testCase "only warnings exit with 0 by default"
            <| fun () ->
                let code, out, _ = runWith warning []
                Expect.equal code 0 "exit code"
                Expect.stringContains out "CG015" "still reported"

            testCase "warnings exit with 1 under --fail-on warning"
            <| fun () ->
                let code, _, _ = runWith warning [ "--fail-on"; "warning" ]
                Expect.equal code 1 "exit code"

            testCase "a clean change exits with 0 under --fail-on warning"
            <| fun () ->
                let code, out, _ = runWith "class B { }" [ "--fail-on"; "warning" ]
                Expect.equal code 0 "exit code"
                Expect.stringContains out "0 errors, 0 warnings, 0 notes" "summary"

            testCase "--format json writes only JSON"
            <| fun () ->
                let code, out, _ = runWith error [ "--format"; "json" ]
                Expect.equal code 1 "exit code"
                use doc = JsonDocument.Parse out
                Expect.equal (doc.RootElement.GetProperty("findings").GetArrayLength()) 1 "one finding"

            testCase "an unknown --since ref is a tool error (exit 2)"
            <| fun () ->
                let code, out, err = runWith error [ "--since"; "no-such-ref" ]
                Expect.equal code 2 "exit code"
                Expect.isEmpty out "nothing on stdout"
                Expect.stringContains err "no-such-ref" "names the ref"

            testCase "an option-like ref is rejected (exit 2)"
            <| fun () ->
                let code, out, err = runWith error [ "--since=--output=x" ]
                Expect.equal code 2 "exit code"
                Expect.isEmpty out "nothing analyzed"
                Expect.isNotEmpty err "message"

            testCase "a directory that is not a repository is a tool error (exit 2)"
            <| fun () ->
                let dir = tempDirectory "agent-gates-no-repo"

                try
                    let code, _, err = runCli [ "--repo"; dir ]
                    Expect.equal code 2 "exit code"
                    Expect.isNotEmpty err "message"
                finally
                    deleteTree dir
        ]
