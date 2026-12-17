module AgentGates.ChangeGuard.Tests.SmokeTests

open Expecto
open AgentGates.ChangeGuard

[<Tests>]
let tests =
    testList
        "Cli"
        [
            testCase "--help exits with 0"
            <| fun () -> Expect.equal (Cli.run [| "--help" |]) 0 "exit code"
            testCase "--version exits with 0"
            <| fun () -> Expect.equal (Cli.run [| "--version" |]) 0 "exit code"
        ]
