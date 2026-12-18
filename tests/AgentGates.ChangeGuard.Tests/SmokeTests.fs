module AgentGates.ChangeGuard.Tests.SmokeTests

open System.IO
open Expecto
open AgentGates.ChangeGuard

let private runCli args =
    use out = new StringWriter()
    use err = new StringWriter()
    let code = Cli.run out err args
    code, out.ToString(), err.ToString()

[<Tests>]
let tests =
    testList
        "Cli"
        [
            testCase "--help prints usage naming the tool and exits with 0"
            <| fun () ->
                let code, out, _ = runCli [| "--help" |]
                Expect.equal code 0 "exit code"
                Expect.stringContains out "change-guard" "usage names the tool"
                Expect.stringContains out "--version" "usage lists --version"

            testCase "--version prints a version and exits with 0"
            <| fun () ->
                let code, out, _ = runCli [| "--version" |]
                Expect.equal code 0 "exit code"
                Expect.isMatch (out.Trim()) @"^\d+\.\d+\.\d+" "prints a semantic version"

            testCase "an unknown argument is a tool error (exit 2)"
            <| fun () ->
                let code, _, err = runCli [| "--no-such-option" |]
                Expect.equal code 2 "exit code"
                Expect.isNotEmpty err "error message"
        ]
