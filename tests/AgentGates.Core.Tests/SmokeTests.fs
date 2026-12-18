module AgentGates.Core.Tests.SmokeTests

open Expecto
open AgentGates.Core

[<Tests>]
let tests =
    testList
        "Version"
        [
            testCase "informationalVersion reads the MinVer version of the Core assembly"
            <| fun () ->
                let version =
                    Version.informationalVersion (System.Reflection.Assembly.Load "AgentGates.Core")

                Expect.notEqual version "0.0.0" "the fallback means the attribute was not read"
                Expect.isMatch version @"^\d+\.\d+\.\d+" "a semantic version"

            testCase "informationalVersion falls back to 0.0.0 without the attribute"
            <| fun () ->
                let assembly =
                    System.Reflection.Emit.AssemblyBuilder.DefineDynamicAssembly(
                        System.Reflection.AssemblyName "NoVersion",
                        System.Reflection.Emit.AssemblyBuilderAccess.Run
                    )

                Expect.equal (Version.informationalVersion assembly) "0.0.0" "fallback"
        ]
