module AgentGates.FsMutate.Tests.CliTests

open System.IO
open Expecto
open AgentGates.FsMutate

let private run (args: string list) =
    use out = new StringWriter()
    use err = new StringWriter()
    let code = Cli.run out err (Array.ofList args)
    code, out.ToString(), err.ToString()

[<Tests>]
let tests =
    testList
        "Command line"
        [
            testCase "--help and --version"
            <| fun () ->
                let code, out, err = run [ "--help" ]
                Expect.equal (code, err) (0, "") "help"
                Expect.stringContains out "dotnet fsmutate" "the command"
                let code, out, err = run [ "--version" ]
                Expect.equal (code, err) (0, "") "version"
                Expect.isMatch (out.Trim()) @"^\d+\.\d+\.\d+" "a version"

            testCase "an unknown option is an error of the tool"
            <| fun () ->
                let code, out, err = run [ "--no-such-option" ]
                Expect.equal (code, out) (2, "") "exit code"
                Expect.stringContains err "--no-such-option" "which one"
        ]
