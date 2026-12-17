module AgentGates.Core.Tests.SmokeTests

open Expecto
open AgentGates.Core

[<Tests>]
let tests =
    testList
        "Version"
        [
            testCase "informationalVersion returns a non-empty version for the Core assembly"
            <| fun () ->
                let version =
                    Version.informationalVersion (System.Reflection.Assembly.Load "AgentGates.Core")

                Expect.isNotEmpty version "version should not be empty"
        ]
