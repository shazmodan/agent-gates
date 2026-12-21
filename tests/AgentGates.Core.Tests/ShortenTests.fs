module AgentGates.Core.Tests.ShortenTests

open Expecto
open AgentGates.Core

[<Tests>]
let tests =
    testCase "a text is shortened with a sign, and never in the middle of a letter"
    <| fun () ->
        for length, text, expected in
            [
                3, "abc", "abc"
                3, "abcd", "ab…"
                3, "", ""
                1, "ab", "…"
                // Two parts of one letter.
                3, "a\U0001F600b", "a…"
                4, "a\U0001F600bc", "a\U0001F600…"
            ] do
            Expect.equal (Text.shorten length text) expected $"{length} of '{text}'"
