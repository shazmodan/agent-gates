module AgentGates.Core.Tests.FindingsTests

open Expecto
open AgentGates.Core

[<Tests>]
let tests =
    testList
        "Findings"
        [
            testCase "fingerprint is 16 lowercase hex characters"
            <| fun () ->
                let fp = Findings.fingerprint "change-guard" "CG010" "src/a.cs" "N.C.M" "x!"
                Expect.isMatch fp "^[0-9a-f]{16}$" "format"

            testCase "fingerprint ignores whitespace differences in the snippet"
            <| fun () ->
                Expect.equal
                    (Findings.fingerprint "t" "R" "p" "s" "a  +\n b")
                    (Findings.fingerprint "t" "R" "p" "s" "a + b")
                    "normalized"

            testCase "fingerprint changes with each identity component"
            <| fun () ->
                let baseFp = Findings.fingerprint "t" "R" "p" "s" "x"

                for other in
                    [
                        Findings.fingerprint "t2" "R" "p" "s" "x"
                        Findings.fingerprint "t" "R2" "p" "s" "x"
                        Findings.fingerprint "t" "R" "p2" "s" "x"
                        Findings.fingerprint "t" "R" "p" "s2" "x"
                        Findings.fingerprint "t" "R" "p" "s" "y"
                    ] do
                    Expect.notEqual other baseFp "differs"

            testCase "fields containing the separator cannot collide"
            <| fun () ->
                Expect.notEqual
                    (Findings.fingerprint "t" "R" "a|b" "c" "x")
                    (Findings.fingerprint "t" "R" "a" "b|c" "x")
                    "shifted separator"
        ]
