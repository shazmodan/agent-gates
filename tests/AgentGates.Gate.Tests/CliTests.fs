module AgentGates.Gate.Tests.CliTests

open System.IO
open Expecto
open AgentGates.Gate
open AgentGates.TestSupport.FixtureRepo

let private runCli (args: string list) =
    use out = new StringWriter()
    use err = new StringWriter()
    let code = Cli.run out err (Array.ofList args)
    code, out.ToString(), err.ToString()

let private withFile (text: string) (use': string -> unit) =
    let directory = tempDirectory "agent-gates-gate"

    try
        let file = Path.Combine(directory, "gate.json")
        File.WriteAllText(file, text)
        use' file
    finally
        deleteTree directory

[<Tests>]
let tests =
    testList
        "Cli"
        [
            testCase "--help prints usage naming the tool and exits with 0"
            <| fun () ->
                let code, out, _ = runCli [ "--help" ]
                Expect.equal code 0 "exit code"
                Expect.stringContains out "gate" "usage names the tool"
                Expect.stringContains out "--config" "usage lists --config"

            testCase "--version prints a version and exits with 0"
            <| fun () ->
                let code, out, _ = runCli [ "--version" ]
                Expect.equal code 0 "exit code"
                Expect.isMatch (out.Trim()) @"^\d+\.\d+\.\d+" "prints a semantic version"

            testCase "an unknown argument is a tool error"
            <| fun () ->
                let code, _, err = runCli [ "--no-such-option" ]
                Expect.equal code 2 "exit code"
                Expect.isNotEmpty err "error message"

            testCase "a configuration that cannot be used is a tool error that names the file and the problem"
            <| fun () ->
                withFile "{ \"stepz\": [] }" (fun file ->
                    let code, out, err = runCli [ "--config"; file ]
                    Expect.equal code 2 "exit code"
                    Expect.isEmpty out "no report"
                    Expect.stringContains err "gate.json" "the file"
                    Expect.stringContains err "stepz" "the problem")

            testCase "text of the configuration cannot control the terminal"
            <| fun () ->
                withFile "{ \"\\u001b[2J\": 1 }" (fun file ->
                    let code, _, err = runCli [ "--config"; file ]
                    Expect.equal code 2 "exit code"
                    Expect.isFalse (err.Contains '\u001b') "no escape character")

            testCase "a valid configuration with a step that cannot run yet is never a success"
            <| fun () ->
                withFile "{ \"steps\": [ { \"id\": \"a\", \"builtin\": \"nuget-audit\" } ] }" (fun file ->
                    use repo = FixtureRepo.CreateFrom [ "a", "a" ]
                    use out = new StringWriter()
                    use err = new StringWriter()

                    let code =
                        Cli.runIn
                            repo.Root
                            System.Threading.CancellationToken.None
                            out
                            err
                            [| "--config"; file; "--since"; "HEAD"; "--no-baseline" |]

                    Expect.equal code 1 "never a success for what did not run"
                    Expect.stringContains (out.ToString()) "step a failed: dotnet list package" "why")

            testCase "a file that is too large is a tool error"
            <| fun () ->
                withFile (System.String(' ', 5_000_000)) (fun file ->
                    let code, _, err = runCli [ "--config"; file ]
                    Expect.equal code 2 "exit code"
                    Expect.stringContains err "too large" "why")

            testCase "an argument cannot control the terminal"
            <| fun () ->
                let code, _, err = runCli [ "--x\u001b[2J" ]
                Expect.equal code 2 "exit code"
                Expect.isFalse (err.Contains '\u001b') "no escape character"

            testCase "a file that is not there is a tool error"
            <| fun () ->
                let code, _, err = runCli [ "--config"; "no-such-gate.json" ]
                Expect.equal code 2 "exit code"
                Expect.stringContains err "no-such-gate.json" "the file"
        ]
